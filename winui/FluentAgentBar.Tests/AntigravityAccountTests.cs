using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace FluentAgentBar.Tests;

public sealed class AntigravityAccountTests
{
    private static readonly AntigravityAccount Original = new("original@example.test", "Original");
    private static readonly AntigravityAccount Alternate = new("alternate@example.test", "Alternate");
    private static readonly AntigravityAccount External = new("external@example.test", "External");

    private const string UsageReport = """
        {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","buckets":[
            {"id":"gemini-5h","window":"5h","remaining_fraction":0.55,"reset_time":"2026-09-15T13:27:48Z"},
            {"id":"gemini-weekly","window":"weekly","remaining_fraction":0.75,"reset_time":"2026-09-18T15:10:21Z"}]}
        ]}}}
        """;

    [Fact]
    public async Task Selection_WaitsForTemporaryProbeAndUsesManagerAlias()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Original);
        fixture.Snapshots.Save(Alternate, Blob(Alternate));
        List<string> selected = [];
        AntigravityAccountService service = new(fixture.Credential, fixture.Snapshots,
            @"Local\FluentAgentBar.Test." + Guid.NewGuid().ToString("N"), selectAccount: alias =>
            {
                selected.Add(alias);
                fixture.Credential.Live = Blob(Alternate);
                return Task.CompletedTask;
            });
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task probe = service.RunUsageAsync(Alternate, async token =>
        {
            started.SetResult();
            await finish.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            return new GeminiProcessResult(0, UsageReport);
        }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task<AntigravitySelection> selection = service.SelectionAsync(default);
        Assert.False(selection.IsCompleted);
        finish.SetResult();
        await probe;
        Assert.Equal(Original.Email, (await selection).ActiveEmail);
        Assert.Contains(Alternate.Email, (await selection).Selectable);
        await service.SelectAsync(Alternate.Email.ToUpperInvariant());
        await service.SelectAsync(Alternate.Email);
        Assert.Equal(Alternate.Label, Assert.Single(selected));
        Assert.Equal(Alternate.Email, (await service.SelectionAsync(default)).ActiveEmail);
        Assert.Equal(1, service.ReadSignInRevision(Alternate.Email));
        Assert.Null(fixture.Snapshots.Restore);
    }

    [Fact]
    public async Task Selection_RejectsMissingAndUnconfirmedAccounts()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Original);
        fixture.Snapshots.Save(Alternate, Blob(Alternate));
        AntigravityAccountService service = new(fixture.Credential, fixture.Snapshots,
            @"Local\FluentAgentBar.Test." + Guid.NewGuid().ToString("N"), selectAccount: _ => Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SelectAsync(External.Email));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SelectAsync(Alternate.Email));
        Assert.Equal(Original.Email, (await service.SelectionAsync(default)).ActiveEmail);
        Assert.Equal(0, service.ReadSignInRevision(Alternate.Email));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    public async Task Fetch_SwapsOnlyForUsageAndRestoresOnEveryExit(string outcome)
    {
        Fixture fixture = new();
        byte[] previous = Blob(Original, "old-original");
        byte[] saved = Blob(Alternate, "old-alternate");
        byte[] refreshed = Blob(Alternate, "fresh-alternate");
        fixture.Credential.Live = previous;
        fixture.Snapshots.Save(Alternate, saved);
        using CancellationTokenSource cancellation = new();
        using GeminiUsageService service = fixture.UsageService((info, token) =>
        {
            if (info.ArgumentList[0] == "--version")
            {
                Assert.Equal(previous, fixture.Credential.Live);
                Assert.Null(fixture.Snapshots.Restore);
                return Task.FromResult(new GeminiProcessResult(0, "1.5.13"));
            }

            Assert.Equal(saved, fixture.Credential.Live);
            Assert.Equal(previous, fixture.Snapshots.Restore?.Original);
            Assert.Equal(Alternate.Email, fixture.Snapshots.Restore?.TemporaryEmail);
            fixture.Credential.Live = refreshed;
            if (outcome == "cancel")
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }

            return Task.FromResult(outcome switch
            {
                "failure" => new GeminiProcessResult(1, """{"status":"ERROR","error":"probe failed"}"""),
                "timeout" => new GeminiProcessResult(1, "", TimedOut: true),
                _ => new GeminiProcessResult(0, UsageReport)
            });
        });

        ProfileConfig profile = GeminiProfileSettings.Create(Alternate);
        if (outcome == "success")
        {
            ProviderUsageSnapshot usage = await service.FetchAsync(profile, cancellation.Token);
            Assert.Equal(Alternate.Email, usage.Email);
            ProfileUsage card = UsageService.MapExternalSnapshot(profile, usage, default);
            Assert.Equal([55, 75], Assert.Single(card.DisplayQuotaGroups).Windows.Select(window => window.RemainingPercent));
            Assert.Contains("5h", Assert.Single(card.DisplayQuotaGroups).ResetsText);
            Assert.Contains("Weekly", Assert.Single(card.DisplayQuotaGroups).ResetsText);
            Assert.Equal("2 profiles", new ProviderUsage("Gemini", "G", [card, card with { Label = "Second" }]).ProfileCountText);
        }
        else if (outcome == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.FetchAsync(profile, cancellation.Token));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.FetchAsync(profile, cancellation.Token));
        }

        Assert.Equal(previous, fixture.Credential.Live);
        Assert.Equal(refreshed, fixture.Snapshots.Read(Alternate.Email));
        Assert.Null(fixture.Snapshots.Restore);
        Assert.Equal(2, fixture.Credential.Writes);
    }

    [Fact]
    public async Task Fetch_UsesActiveAccountWithoutSwapAndRefreshesItsSnapshot()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Original);
        byte[] refreshed = Blob(Original, "fresh");
        using GeminiUsageService service = fixture.UsageService(async (_, _) =>
        {
            await Task.Yield();
            Assert.Null(fixture.Snapshots.Restore);
            fixture.Credential.Live = refreshed;
            return new GeminiProcessResult(0, UsageReport);
        }, addVersion: true);

        ProviderUsageSnapshot snapshot = await service.FetchAsync(GeminiProfileSettings.Create(Original), CancellationToken.None);
        Assert.Equal(Original.Email, snapshot.Email);
        Assert.Equal(refreshed, fixture.Snapshots.Read(Original.Email));
        Assert.Equal(0, fixture.Credential.Writes);
        Assert.Equal(0, fixture.Credential.Deletes);
        Assert.Equal(0, fixture.Snapshots.RestoreWrites);
    }

    [Fact]
    public async Task Fetch_WithoutAnOriginalEntry_DeletesTheTemporaryEntry()
    {
        Fixture fixture = new();
        fixture.Snapshots.Save(Alternate, Blob(Alternate));
        using GeminiUsageService service = fixture.UsageService((_, _) =>
        {
            Assert.Equal(Alternate.Email, AntigravityAccountService.GetEmail(fixture.Credential.Live));
            Assert.Null(fixture.Snapshots.Restore!.Original);
            return Task.FromResult(new GeminiProcessResult(0, UsageReport));
        }, addVersion: true);

        await service.FetchAsync(GeminiProfileSettings.Create(Alternate), CancellationToken.None);
        Assert.Null(fixture.Credential.Live);
        Assert.Null(fixture.Snapshots.Restore);
        Assert.Equal(1, fixture.Credential.Deletes);
    }

    [Fact]
    public async Task Fetch_DoesNotClobberOrReportAnotherAccountAfterAnExternalSwitch()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Original);
        byte[] saved = Blob(Alternate);
        fixture.Snapshots.Save(Alternate, saved);
        byte[] external = Blob(External);
        using GeminiUsageService service = fixture.UsageService((_, _) =>
        {
            fixture.Credential.Live = external;
            return Task.FromResult(new GeminiProcessResult(0, UsageReport));
        }, addVersion: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.FetchAsync(GeminiProfileSettings.Create(Alternate), CancellationToken.None));
        Assert.Equal(external, fixture.Credential.Live);
        Assert.Equal(saved, fixture.Snapshots.Read(Alternate.Email));
        Assert.Null(fixture.Snapshots.Restore);
        Assert.Equal(1, fixture.Credential.Writes);
    }

    [Fact]
    public async Task Fetch_AbortsBeforeWritingIfTheEntryChangesWhilePreparingTheJournal()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Original);
        fixture.Snapshots.Save(Alternate, Blob(Alternate));
        byte[] external = Blob(Alternate, "external-login-to-requested-account");
        fixture.Snapshots.OnWriteRestore = () => fixture.Credential.Live = external;

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Accounts.RunUsageAsync(
            Alternate, _ => throw new Xunit.Sdk.XunitException("The usage probe should not run."), CancellationToken.None));

        Assert.Equal(external, fixture.Credential.Live);
        Assert.Equal(0, fixture.Credential.Writes);
        Assert.Null(fixture.Snapshots.Restore);
    }

    [Fact]
    public async Task Shutdown_CancelsTheProbeAndWaitsForTheOriginalCredentialToBeRestored()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Original);
        fixture.Snapshots.Save(Alternate, Blob(Alternate));
        TaskCompletionSource active = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<AntigravityUsageResult> pending = fixture.Accounts.RunUsageAsync(Alternate, async token =>
        {
            active.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new GeminiProcessResult(0, UsageReport);
        }, CancellationToken.None);
        await active.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await fixture.Accounts.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(Blob(Original), fixture.Credential.Live);
        Assert.Null(fixture.Snapshots.Restore);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task StartupRecovery_RespectsTheGuard(bool originalExists, bool temporaryStillLive)
    {
        Fixture fixture = new();
        byte[]? original = originalExists ? Blob(Original) : null;
        byte[] live = Blob(temporaryStillLive ? Alternate : External);
        fixture.Credential.Live = live;
        fixture.Snapshots.WriteRestore(new AntigravityRestore(original, Alternate.Email));

        await fixture.Accounts.RecoverAsync();

        Assert.Equal(temporaryStillLive ? original : live, fixture.Credential.Live);
        Assert.Null(fixture.Snapshots.Restore);
    }

    [Fact]
    public async Task StartupRecovery_RetainsTheJournalUntilCredentialWriteSucceeds()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Alternate);
        fixture.Credential.FailNextWrite = true;
        fixture.Snapshots.WriteRestore(new AntigravityRestore(Blob(Original), Alternate.Email));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Accounts.RecoverAsync());
        Assert.NotNull(fixture.Snapshots.Restore);
        await fixture.Accounts.RecoverAsync();
        Assert.Equal(Original.Email, AntigravityAccountService.GetEmail(fixture.Credential.Live));
        Assert.Null(fixture.Snapshots.Restore);
    }

    [Fact]
    public async Task Fetch_SerializesTwoInstancesAndKeepsCachesSeparatePerEmail()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Original);
        fixture.Snapshots.Save(Alternate, Blob(Alternate));
        TaskCompletionSource active = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using GeminiUsageService service = fixture.UsageService(async (_, _) =>
        {
            Interlocked.Increment(ref calls);
            if (AntigravityAccountService.GetEmail(fixture.Credential.Live) == Alternate.Email)
            {
                active.TrySetResult();
                await released.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }

            return new GeminiProcessResult(0, UsageReport);
        }, addVersion: true);

        ProfileConfig alternate = GeminiProfileSettings.Create(Alternate);
        ProfileConfig original = GeminiProfileSettings.Create(Original);
        Task<ProviderUsageSnapshot> first = service.FetchAsync(alternate, CancellationToken.None);
        await active.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using CancellationTokenSource cancellation = new();
        try
        {
            // A second service has a different in-process gate but uses the same named mutex.
            Task<IReadOnlyList<AntigravityAccount>> competing = fixture.NewAccountService().DetectAsync(cancellation.Token);
            await Assert.ThrowsAsync<TimeoutException>(() => competing.WaitAsync(TimeSpan.FromMilliseconds(100)));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => competing.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            released.TrySetResult();
        }

        Assert.Equal(Alternate.Email, (await first).Email);
        Assert.Equal(Original.Email, (await service.FetchAsync(original, CancellationToken.None)).Email);
        Assert.Equal(Alternate.Email, (await service.FetchAsync(alternate, CancellationToken.None)).Email);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task LegacyProfile_FollowsTheLiveEntryWhenItsRevisionChanges()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Original);
        using GeminiUsageService service = fixture.UsageService((_, _) => Task.FromResult(new GeminiProcessResult(0, UsageReport)), addVersion: true);

        ProfileConfig legacy = new() { Provider = "gemini", Home = AppConfigStore.DefaultGeminiHome };
        Assert.Equal(Original.Email, (await service.FetchAsync(legacy, CancellationToken.None)).Email);
        fixture.Credential.Live = Blob(External);
        Assert.Equal(External.Email, (await service.FetchAsync(legacy, CancellationToken.None)).Email);
        Assert.Equal(0, fixture.Snapshots.RestoreWrites);
    }

    [Fact]
    public async Task Detection_DeduplicatesAndImportBacksUpLiveAccount()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Original);
        fixture.Snapshots.Save(Alternate, Blob(Alternate));
        Assert.Equal([Alternate, Original with { Label = "original" }], await fixture.Accounts.DetectAsync(CancellationToken.None));
        await fixture.Accounts.ImportAsync(Original, CancellationToken.None);
        Assert.Equal(Blob(Original), fixture.Snapshots.Read(Original.Email));
        Assert.Equal([Alternate, Original], await fixture.Accounts.DetectAsync(CancellationToken.None));
        Assert.Equal(0, fixture.Credential.Writes);
    }

    [Fact]
    public async Task SignIn_SavesBothAccountsAndStopsTheProcessBeforeRestoring()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Original);
        bool stopped = false;
        AntigravityAccount signedIn = await fixture.Accounts.SignInAsync("Personal", [Original], () =>
        {
            Assert.Null(fixture.Credential.Live);
            Assert.Equal(Blob(Original), fixture.Snapshots.Restore?.Original);
            fixture.Credential.Live = Blob(Alternate);
            return new LoginSession(() =>
            {
                Assert.Equal(Alternate.Email, fixture.Snapshots.Restore?.TemporaryEmail);
                fixture.Credential.Live = Blob(Alternate, "fresh");
                stopped = true;
            });
        }, CancellationToken.None);

        Assert.True(stopped);
        Assert.Equal(Alternate with { Label = "Personal" }, signedIn);
        Assert.Equal(Blob(Original), fixture.Credential.Live);
        Assert.Equal(Blob(Original), fixture.Snapshots.Read(Original.Email));
        Assert.Equal(Blob(Alternate, "fresh"), fixture.Snapshots.Read(Alternate.Email));
        Assert.Null(fixture.Snapshots.Restore);
    }

    [Fact]
    public async Task SignIn_RefreshesAnExistingAccountAndOnlyInvalidatesThatAccountsCache()
    {
        Fixture fixture = new();
        fixture.Credential.Live = Blob(Original);
        fixture.Snapshots.Save(Alternate, Blob(Alternate));
        List<string?> probed = [];
        using GeminiUsageService service = fixture.UsageService((_, _) =>
        {
            probed.Add(AntigravityAccountService.GetEmail(fixture.Credential.Live));
            return Task.FromResult(new GeminiProcessResult(0, UsageReport));
        }, addVersion: true);
        ProfileConfig original = GeminiProfileSettings.Create(Original);
        ProfileConfig alternate = GeminiProfileSettings.Create(Alternate);
        await service.FetchAsync(original, CancellationToken.None);
        await service.FetchAsync(alternate, CancellationToken.None);

        byte[] refreshed = Blob(Alternate, "re-signed-in");
        await fixture.Accounts.SignInAsync(null, [Original, Alternate], () =>
        {
            fixture.Credential.Live = refreshed;
            return new LoginSession(() => { });
        }, CancellationToken.None);

        Assert.Equal(refreshed, fixture.Snapshots.Read(Alternate.Email));
        Assert.Equal(Alternate, fixture.Snapshots.List().Single(account => account.Email == Alternate.Email));
        await service.FetchAsync(original, CancellationToken.None);
        await service.FetchAsync(alternate, CancellationToken.None);
        Assert.Equal([Original.Email, Alternate.Email, Alternate.Email], probed);
        Assert.Equal(Blob(Original), fixture.Credential.Live);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignIn_RestoresAfterTimeoutOrCancel(bool cancel)
    {
        Fixture fixture = new(new ElapsedLoginClock());
        fixture.Credential.Live = Blob(Original);
        using CancellationTokenSource cancellation = new();
        bool stopped = false;
        Func<Task> signIn = () => fixture.Accounts.SignInAsync(null, [], () =>
        {
            if (cancel)
            {
                cancellation.Cancel();
            }

            return new LoginSession(() => stopped = true);
        }, cancellation.Token);

        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(signIn);
        }
        else
        {
            await Assert.ThrowsAsync<TimeoutException>(signIn);
        }

        Assert.True(stopped);
        Assert.Equal(Blob(Original), fixture.Credential.Live);
        Assert.Null(fixture.Snapshots.Restore);
    }

    [Fact]
    public void SnapshotStore_ReadsAndWritesTheRotationScriptsDpapiFormat()
    {
        using TempPaths paths = new();
        AntigravityAccountStore store = new(paths.Directory, paths.Restore);
        byte[] original = Blob(Original);
        byte[] external = Blob(External);
        WriteScriptSnapshot(paths, "name-unrelated-to-email", original);
        WriteScriptSnapshot(paths, "_previous", external);
        File.WriteAllBytes(Path.Combine(paths.Directory, "corrupt.bin"), [1, 2, 3]);

        Assert.Equal(Original with { Label = "name-unrelated-to-email" }, Assert.Single(store.List()));
        Assert.Equal(original, store.Read(Original.Email.ToUpperInvariant()));
        Assert.Null(store.Read(External.Email));

        byte[] alternate = Blob(Alternate);
        store.Save(Alternate with { Label = "Name unrelated to email" }, alternate);
        Assert.Equal(alternate, ReadScriptSnapshot(paths, "name-unrelated-to-email-2"));
        Assert.Equal(original, ReadScriptSnapshot(paths, "name-unrelated-to-email"));
        byte[] refreshed = Blob(Original, "fresh");
        store.Save(Original with { Label = "Renamed" }, refreshed);
        Assert.Equal(refreshed, ReadScriptSnapshot(paths, "name-unrelated-to-email"));
        Assert.False(File.Exists(Path.Combine(paths.Directory, "renamed.bin")));

        store.WriteRestore(new AntigravityRestore(original, Alternate.Email));
        Assert.Equal(original, store.ReadRestore()!.Original);
        Assert.Equal(Alternate.Email, store.ReadRestore()!.TemporaryEmail);
        store.ClearRestore();
        Assert.Null(store.ReadRestore());
    }

    private static void WriteScriptSnapshot(TempPaths paths, string name, byte[] blob) => File.WriteAllBytes(
        Path.Combine(paths.Directory, name + ".bin"), ProtectedData.Protect(blob, null, DataProtectionScope.CurrentUser));

    private static byte[] ReadScriptSnapshot(TempPaths paths, string name) => ProtectedData.Unprotect(
        File.ReadAllBytes(Path.Combine(paths.Directory, name + ".bin")), null, DataProtectionScope.CurrentUser);

    private static byte[] Blob(AntigravityAccount account, string tag = "test") => Encoding.UTF8.GetBytes(
        $$"""{"token":{"access_token":"{{tag}}"},"auth_method":"consumer","id_token_email":"{{account.Email}}"}""");

    private sealed class Fixture(TimeProvider? timeProvider = null)
    {
        private readonly string _mutexName = @"Local\FluentAgentBar.Test." + Guid.NewGuid().ToString("N");
        private AntigravityAccountService? _accounts;
        public FakeCredential Credential { get; } = new();
        public FakeSnapshots Snapshots { get; } = new();
        public AntigravityAccountService Accounts => _accounts ??= NewAccountService();
        public AntigravityAccountService NewAccountService() => new(Credential, Snapshots, _mutexName, timeProvider);

        public GeminiUsageService UsageService(
            Func<ProcessStartInfo, CancellationToken, Task<GeminiProcessResult>> run, bool addVersion = false) =>
            new(new HttpClient(), () => null, () => "fake-agy.exe",
                (info, token) => addVersion && info.ArgumentList[0] == "--version"
                    ? Task.FromResult(new GeminiProcessResult(0, "1.5.13"))
                    : run(info, token), antigravityAccounts: Accounts);
    }

    private sealed class FakeCredential : IAntigravityCredentialStore
    {
        private byte[]? _live;
        private long _revision;
        public int Writes { get; private set; }
        public int Deletes { get; private set; }
        public bool FailNextWrite { get; set; }
        public byte[]? Live
        {
            get => _live;
            set { _live = value; _revision++; }
        }

        public byte[]? Read() => Live?.ToArray();
        public long? ReadRevision() => Live is null ? null : _revision;
        public void Write(byte[] blob)
        {
            if (FailNextWrite)
            {
                FailNextWrite = false;
                throw new InvalidOperationException("Injected write failure.");
            }

            Writes++;
            Live = blob.ToArray();
        }

        public void Delete() { Deletes++; Live = null; }
    }

    private sealed class FakeSnapshots : IAntigravityAccountStore
    {
        private readonly Dictionary<string, (AntigravityAccount Account, byte[] Blob)> _saved = new(StringComparer.OrdinalIgnoreCase);
        public AntigravityRestore? Restore { get; private set; }
        public Action? OnWriteRestore { get; set; }
        public int RestoreWrites { get; private set; }
        public IReadOnlyList<AntigravityAccount> List() => _saved.Values.Select(entry => entry.Account).ToList();
        public byte[]? Read(string email) => _saved.TryGetValue(email, out var entry) ? entry.Blob.ToArray() : null;
        public void Save(AntigravityAccount account, byte[] blob) => _saved[account.Email] = (account, blob.ToArray());
        public AntigravityRestore? ReadRestore() => Restore is null ? null : Clone(Restore);
        public void WriteRestore(AntigravityRestore restore)
        {
            RestoreWrites++;
            Restore = Clone(restore);
            OnWriteRestore?.Invoke();
        }
        public void ClearRestore() => Restore = null;
        private static AntigravityRestore Clone(AntigravityRestore restore) => restore with { Original = restore.Original?.ToArray() };
    }

    private sealed class LoginSession(Action stop) : IAntigravityLoginSession
    {
        public bool HasExited => false;
        public void Dispose() => stop();
    }

    private sealed class ElapsedLoginClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks += TimeSpan.FromMinutes(6).Ticks;
    }

    private sealed class TempPaths : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "fluent-agentbar-accounts-tests-" + Guid.NewGuid().ToString("N"));
        public string Directory { get; }
        public string Restore => Path.Combine(_root, "agy-swap-restore.bin");

        public TempPaths()
        {
            Directory = Path.Combine(_root, "accounts");
            System.IO.Directory.CreateDirectory(Directory);
        }

        public void Dispose() => System.IO.Directory.Delete(_root, recursive: true);
    }
}
