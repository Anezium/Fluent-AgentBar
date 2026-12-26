using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace FluentAgentBar;

internal interface IAntigravityCredentialStore
{
    byte[]? Read();
    long? ReadRevision();
    void Write(byte[] blob);
    void Delete();
}

internal interface IAntigravityLoginSession : IDisposable
{
    bool HasExited { get; }
}

internal sealed record AntigravityUsageResult(GeminiProcessResult Report, string? Email, long? Revision = null);

internal sealed record AntigravitySelection(string? ActiveEmail, IReadOnlySet<string> Selectable);

// Every app-owned agy session uses the same slot, including legacy no-email profiles.
// Keep it exclusive until the child has stopped and the original has been restored.
internal sealed class AntigravityAccountService(
    IAntigravityCredentialStore credentials,
    IAntigravityAccountStore accounts,
    string mutexName,
    TimeProvider? timeProvider = null,
    Func<string, Task>? selectAccount = null)
{
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LoginPollInterval = TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, long> _signInRevisions = new(StringComparer.OrdinalIgnoreCase);

    internal static AntigravityAccountService Default { get; } = new(
        new WindowsAntigravityCredentialStore(),
        new AntigravityAccountStore(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy-accounts", "accounts"),
            Path.Combine(AppConfigStore.ConfigDirectory, "agy-swap-restore.bin")),
        @"Local\FluentAgentBar.AgyCredentialSwap");

    internal Task RecoverAsync(CancellationToken token = default) =>
        WithSlotAsync(_ => Task.FromResult(true), token);

    private static readonly string AccountHelper = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy-accounts", "agy-account.ps1");

    // Sample the selection only after any temporary quota probe has restored the user's account.
    internal Task<AntigravitySelection> SelectionAsync(CancellationToken token) => WithSlotAsync(_ =>
    {
        HashSet<string> selectable = new(StringComparer.OrdinalIgnoreCase);
        if (selectAccount is not null || File.Exists(AccountHelper))
        {
            selectable.UnionWith(accounts.List().Select(account => account.Email));
        }

        return Task.FromResult(new AntigravitySelection(ReadLiveEmail(), selectable));
    }, token);

    internal Task SelectAsync(string email, CancellationToken token = default) => WithSlotAsync(async operationToken =>
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new InvalidOperationException("Choose a named Gemini profile in Settings.");
        }

        if (SameEmail(email, ReadLiveEmail()))
        {
            return false;
        }

        // Resolve the installed manager's alias by email, never from an editable display label.
        AntigravityAccount account = accounts.List().FirstOrDefault(item => SameEmail(item.Email, email))
            ?? throw new InvalidOperationException("Sign in to this Gemini profile again from Settings.");
        operationToken.ThrowIfCancellationRequested();
        await (selectAccount ?? SelectWithManagerAsync)(account.Label).ConfigureAwait(false);
        if (!SameEmail(email, ReadLiveEmail()))
        {
            throw new InvalidOperationException("Antigravity did not confirm the requested account. Refresh and retry.");
        }

        AdvanceSignInRevision(account.Email);
        return true;
    }, token);

    private static async Task SelectWithManagerAsync(string alias)
    {
        if (!File.Exists(AccountHelper) || string.IsNullOrWhiteSpace(alias) || alias.StartsWith('-') ||
            alias.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || alias.Contains('[') || alias.Contains(']'))
        {
            throw new InvalidOperationException("The selected account is unavailable in agy-account.");
        }

        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-File", AccountHelper, "use", alias }
        };
        // Once started, wait for the manager to finish before releasing the shared slot.
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start agy-account.");
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException("agy-account failed. Check this Gemini account in Settings.");
        }
    }

    internal async Task StopAsync()
    {
        _lifetime.Cancel();
        // Wait for the worker's finally block before the desktop app exits.
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }

    internal Task<long?> ReadLiveRevisionAsync(CancellationToken token) =>
        WithSlotAsync(_ => Task.FromResult(credentials.ReadRevision()), token);

    internal long ReadSignInRevision(string email) => _signInRevisions.GetValueOrDefault(email);

    private void AdvanceSignInRevision(string email) => _signInRevisions.AddOrUpdate(email, 1, (_, value) => value + 1);

    internal Task<IReadOnlyList<AntigravityAccount>> DetectAsync(CancellationToken token) => WithSlotAsync(_ =>
    {
        List<AntigravityAccount> detected = [.. accounts.List()];
        string? email = ReadLiveEmail();
        if (email is not null && !detected.Any(account => SameEmail(account.Email, email)))
        {
            detected.Add(new AntigravityAccount(email, AntigravityAccount.DefaultLabel(email)));
        }

        return Task.FromResult<IReadOnlyList<AntigravityAccount>>(detected);
    }, token);

    internal Task ImportAsync(AntigravityAccount account, CancellationToken token) => WithSlotAsync(_ =>
    {
        byte[]? live = credentials.Read();
        byte[]? saved = null;
        try
        {
            if (live is not null && Matches(live, account.Email))
            {
                accounts.Save(account, live);
            }
            else if ((saved = accounts.Read(account.Email)) is null || !Matches(saved, account.Email))
            {
                throw new ProviderLoginRequiredException("This Antigravity account is no longer available. Sign in again to add it.");
            }

            AdvanceSignInRevision(account.Email);
            return Task.FromResult(true);
        }
        finally
        {
            Clear(live);
            Clear(saved);
        }
    }, token);

    internal Task<AntigravityUsageResult> RunUsageAsync(
        AntigravityAccount? requested,
        Func<CancellationToken, Task<GeminiProcessResult>> run,
        CancellationToken token) => WithSlotAsync(async operationToken =>
    {
        if (requested is null)
        {
            if (credentials.ReadRevision() is null)
            {
                throw new ProviderLoginRequiredException("Antigravity is not signed in. Run 'agy' or use Login in Settings, then refresh.");
            }

            GeminiProcessResult report = await run(operationToken).ConfigureAwait(false);
            return new AntigravityUsageResult(report, ReadLiveEmail(), credentials.ReadRevision());
        }

        byte[]? original = credentials.Read();
        byte[]? alternate = null;
        try
        {
            if (Matches(original, requested.Email))
            {
                return await RunForAccountAsync(requested, run, operationToken).ConfigureAwait(false);
            }

            alternate = accounts.Read(requested.Email);
            if (alternate is null || !Matches(alternate, requested.Email))
            {
                throw new ProviderLoginRequiredException("No saved Antigravity sign-in for this account. Sign in again from Settings.");
            }

            AntigravityRestore restore = new(original, requested.Email);
            PrepareRestore(restore, operationToken);
            try
            {
                credentials.Write(alternate);
                return await RunForAccountAsync(requested, run, operationToken).ConfigureAwait(false);
            }
            finally
            {
                FinishRestore(restore);
            }
        }
        finally
        {
            Clear(alternate);
            Clear(original);
        }
    }, token);

    private async Task<AntigravityUsageResult> RunForAccountAsync(
        AntigravityAccount account,
        Func<CancellationToken, Task<GeminiProcessResult>> run,
        CancellationToken token)
    {
        bool sameAccount = false;
        GeminiProcessResult report;
        try
        {
            report = await run(token).ConfigureAwait(false);
        }
        finally
        {
            // Even a failed command can refresh OAuth. Never capture someone else's account.
            byte[]? refreshed = credentials.Read();
            try
            {
                sameAccount = refreshed is not null && Matches(refreshed, account.Email);
                if (sameAccount)
                {
                    accounts.Save(account, refreshed!);
                }
            }
            finally
            {
                Clear(refreshed);
            }
        }

        if (!sameAccount)
        {
            throw new InvalidOperationException("The active Antigravity account changed during refresh. Try again.");
        }

        return new AntigravityUsageResult(report, account.Email);
    }

    internal Task<AntigravityAccount> SignInAsync(
        string? label,
        IReadOnlyList<AntigravityAccount> knownAccounts,
        Func<IAntigravityLoginSession> startLogin,
        CancellationToken token) => WithSlotAsync(async operationToken =>
    {
        byte[]? original = credentials.Read();
        try
        {
            SaveKnownOriginal(original, knownAccounts);
            AntigravityRestore restore = new(original, null, RestoreIfMissing: true);
            PrepareRestore(restore, operationToken);
            try
            {
                if (original is not null)
                {
                    credentials.Delete();
                }

                TimeProvider clock = timeProvider ?? TimeProvider.System;
                long startedAt = clock.GetTimestamp();
                AntigravityAccount account;
                using (IAntigravityLoginSession session = startLogin())
                {
                    while (true)
                    {
                        if (ReadLiveEmail() is { } email)
                        {
                            restore = restore with { TemporaryEmail = email };
                            accounts.WriteRestore(restore);
                            operationToken.ThrowIfCancellationRequested();
                            account = new AntigravityAccount(email, label ?? AntigravityAccount.DefaultLabel(email));
                            break;
                        }

                        operationToken.ThrowIfCancellationRequested();
                        if (session.HasExited)
                        {
                            throw new InvalidOperationException("Antigravity closed before Google sign-in finished.");
                        }

                        if (clock.GetElapsedTime(startedAt) >= LoginTimeout)
                        {
                            throw new TimeoutException("Google sign-in did not finish within five minutes.");
                        }

                        // Check the slot once more on cancellation so a just-completed login
                        // can still be guarded and undone before the operation exits.
                        try
                        {
                            await Task.Delay(LoginPollInterval, clock, operationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
                        {
                        }
                    }
                }

                byte[]? signedIn = credentials.Read();
                try
                {
                    if (signedIn is null || !Matches(signedIn, account.Email))
                    {
                        throw new InvalidOperationException("The active Antigravity account changed during sign-in. Try again.");
                    }

                    accounts.Save(knownAccounts.FirstOrDefault(known => SameEmail(known.Email, account.Email)) ?? account, signedIn);
                    AdvanceSignInRevision(account.Email);
                    return account;
                }
                finally
                {
                    Clear(signedIn);
                }
            }
            finally
            {
                FinishRestore(restore);
            }
        }
        finally
        {
            Clear(original);
        }
    }, token);

    private void SaveKnownOriginal(byte[]? original, IReadOnlyList<AntigravityAccount> knownAccounts)
    {
        if (original is not null && GetEmail(original) is { } email &&
            (knownAccounts.FirstOrDefault(account => SameEmail(account.Email, email)) ??
                accounts.List().FirstOrDefault(account => SameEmail(account.Email, email))) is { } known)
        {
            accounts.Save(known, original);
        }
    }

    private void Recover()
    {
        if (accounts.ReadRestore() is { } restore)
        {
            try
            {
                FinishRestore(restore);
            }
            finally
            {
                Clear(restore.Original);
            }
        }
    }

    private void PrepareRestore(AntigravityRestore restore, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        accounts.WriteRestore(restore);
        try
        {
            // External agy tools don't necessarily share the mutex. Recheck after the
            // journal flush so we don't replace a newer login with the saved one.
            byte[]? current = credentials.Read();
            try
            {
                if (current is null ? restore.Original is not null :
                    restore.Original is null || !current.AsSpan().SequenceEqual(restore.Original))
                {
                    throw new InvalidOperationException("The active Antigravity sign-in changed. Try again.");
                }

                token.ThrowIfCancellationRequested();
            }
            finally
            {
                Clear(current);
            }
        }
        catch
        {
            // Nothing has been installed by this transaction yet.
            accounts.ClearRestore();
            throw;
        }
    }

    private void FinishRestore(AntigravityRestore restore)
    {
        byte[]? current = credentials.Read();
        try
        {
            if ((current is null && restore.RestoreIfMissing) || Matches(current, restore.TemporaryEmail))
            {
                if (restore.Original is { } original)
                {
                    credentials.Write(original);
                }
                else if (current is not null)
                {
                    credentials.Delete();
                }
            }

            // Keep the journal if a native read/write/delete threw, so startup can retry.
            accounts.ClearRestore();
        }
        finally
        {
            Clear(current);
        }
    }

    private async Task<T> WithSlotAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken callerToken)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _lifetime.Token);
        CancellationToken token = linked.Token;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Mutex ownership is thread-affine. The worker holds it across asynchronous
            // CLI I/O and releases it on the acquiring thread, without blocking the UI.
            return await Task.Run(() =>
            {
                using Mutex mutex = new(false, mutexName);
                try
                {
                    if (WaitHandle.WaitAny([mutex, token.WaitHandle]) != 0)
                    {
                        throw new OperationCanceledException(token);
                    }
                }
                catch (AbandonedMutexException)
                {
                    // Owning an abandoned mutex is how we recover after a crash.
                }

                try
                {
                    token.ThrowIfCancellationRequested();
                    Recover();
                    return action(token).GetAwaiter().GetResult();
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }, token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string? ReadLiveEmail()
    {
        byte[]? blob = credentials.Read();
        try
        {
            return GetEmail(blob);
        }
        finally
        {
            Clear(blob);
        }
    }

    internal static string? GetEmail(byte[]? blob)
    {
        if (blob is null)
        {
            return null;
        }

        if (Array.IndexOf(blob, (byte)0) >= 0)
        {
            return GeminiUsageService.ReadAntigravityAccountEmail(WindowsCredentialStore.DecodeBlob(blob));
        }

        try
        {
            ReadOnlyMemory<byte> json = blob;
            if (json.Span.StartsWith("\ufeff"u8))
            {
                json = json[3..];
            }

            using JsonDocument document = JsonDocument.Parse(json);
            return GeminiUsageService.ReadAntigravityAccountEmail(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static bool Matches(byte[]? blob, string? email) => email is not null && SameEmail(GetEmail(blob), email);

    internal static bool SameEmail(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static void Clear(byte[]? blob)
    {
        if (blob is not null)
        {
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    private sealed class WindowsAntigravityCredentialStore : IAntigravityCredentialStore
    {
        private const string Target = GeminiUsageService.AntigravityCredentialTarget;

        public byte[]? Read() => WindowsCredentialStore.ReadGenericBlobBytes(Target);
        public long? ReadRevision() => WindowsCredentialStore.ReadGenericLastWritten(Target);

        public void Write(byte[] blob)
        {
            if (!WindowsCredentialStore.WriteGenericBlob(Target, "antigravity", blob))
            {
                throw new InvalidOperationException("Could not write the Antigravity entry in Windows Credential Manager.");
            }
        }

        public void Delete()
        {
            if (!WindowsCredentialStore.DeleteGeneric(Target))
            {
                throw new InvalidOperationException("Could not clear the Antigravity entry in Windows Credential Manager.");
            }
        }
    }
}
