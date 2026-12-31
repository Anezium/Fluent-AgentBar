using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FluentAgentBar;

internal sealed record AntigravityAccount(string Email, string Label)
{
    public static string DefaultLabel(string email) => email.Split('@', 2)[0];
}

// The original is opaque, including for CLI builds that don't expose an email.
// A null TemporaryEmail means a sign-in has cleared the slot but hasn't seen a login yet.
internal sealed record AntigravityRestore(byte[]? Original, string? TemporaryEmail, bool RestoreIfMissing = false);

internal interface IAntigravityAccountStore
{
    IReadOnlyList<AntigravityAccount> List();
    byte[]? Read(string email);
    void Save(AntigravityAccount account, byte[] blob);
    AntigravityRestore? ReadRestore();
    void WriteRestore(AntigravityRestore restore);
    void ClearRestore();
}

internal sealed class AntigravityAccountStore(string directory, string restorePath) : IAntigravityAccountStore
{
    private const DataProtectionScope Scope = DataProtectionScope.CurrentUser;

    public IReadOnlyList<AntigravityAccount> List() => ReadSnapshots()
        .Select(snapshot => snapshot.Account)
        .DistinctBy(account => account.Email, StringComparer.OrdinalIgnoreCase)
        .ToList();

    public byte[]? Read(string email)
    {
        SnapshotFile? file = Find(email);
        return file is null ? null : ReadMatching(file.Path, email);
    }

    public void Save(AntigravityAccount account, byte[] blob)
    {
        if (!AntigravityAccountService.Matches(blob, account.Email))
        {
            throw new InvalidOperationException("The Antigravity credential belongs to a different account.");
        }

        SnapshotFile? existing = Find(account.Email);
        if (existing is not null && UpdateSnapshot(existing.Path, account.Email, blob))
        {
            return;
        }

        string slug = Slug(account.Label);
        for (int suffix = 1; ; suffix++)
        {
            string path = Path.Combine(directory, (suffix == 1 ? slug : $"{slug}-{suffix}") + ".bin");
            if (File.Exists(path))
            {
                if (UpdateSnapshot(path, account.Email, blob))
                {
                    return;
                }

                continue;
            }

            try
            {
                WriteProtected(path, blob, overwrite: false);
                return;
            }
            catch (IOException) when (File.Exists(path))
            {
                // The rotation script may have created this name while we were scanning.
                if (UpdateSnapshot(path, account.Email, blob))
                {
                    return;
                }
            }
        }
    }

    public AntigravityRestore? ReadRestore()
    {
        byte[] plain;
        try
        {
            plain = ReadProtected(restorePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<AntigravityRestore>(plain)
                ?? throw new InvalidDataException("The Antigravity restore file is invalid.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The Antigravity restore file is invalid.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public void WriteRestore(AntigravityRestore restore)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(restore);
        try
        {
            WriteProtected(restorePath, plain, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public void ClearRestore() => File.Delete(restorePath);

    private SnapshotFile? Find(string email) => ReadSnapshots().FirstOrDefault(file =>
        string.Equals(file.Account.Email, email, StringComparison.OrdinalIgnoreCase));

    private IEnumerable<SnapshotFile> ReadSnapshots()
    {
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        foreach (string path in Directory.EnumerateFiles(directory, "*.bin")
                     .OrderByDescending(File.GetLastWriteTimeUtc).ThenBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            string label = Path.GetFileNameWithoutExtension(path);
            if (string.Equals(label, "_previous", StringComparison.OrdinalIgnoreCase) ||
                TryReadSnapshot(path) is not { } blob)
            {
                continue;
            }

            string? email;
            try
            {
                email = AntigravityAccountService.GetEmail(blob);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(blob);
            }

            if (email is not null)
            {
                yield return new SnapshotFile(path, new AntigravityAccount(email, label));
            }
        }
    }

    private static byte[]? ReadMatching(string path, string email)
    {
        byte[]? blob = TryReadSnapshot(path);
        if (blob is null || AntigravityAccountService.Matches(blob, email))
        {
            return blob;
        }

        CryptographicOperations.ZeroMemory(blob);
        return null;
    }

    private static bool UpdateSnapshot(string path, string email, byte[] blob)
    {
        if (ReadMatching(path, email) is not { } old)
        {
            return false;
        }

        try
        {
            if (!old.AsSpan().SequenceEqual(blob))
            {
                WriteProtected(path, blob, overwrite: true);
            }

            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(old);
        }
    }

    private static byte[]? TryReadSnapshot(string path)
    {
        try
        {
            return ReadProtected(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // A stale or inaccessible snapshot must not hide the rest of the accounts.
            return null;
        }
    }

    private static byte[] ReadProtected(string path) => ProtectedData.Unprotect(File.ReadAllBytes(path), null, Scope);

    private static void WriteProtected(string path, byte[] plaintext, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream stream = new(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(ProtectedData.Protect(plaintext, null, Scope));
                stream.Flush(flushToDisk: true);
            }

            File.Move(pending, path, overwrite);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    private static string Slug(string label)
    {
        string slug = Regex.Replace(label.ToLowerInvariant(), @"[^\p{L}\p{Nd}]+", "-").Trim('-');
        slug = slug[..Math.Min(slug.Length, 64)].TrimEnd('-');
        if (slug.Length == 0)
        {
            return "account";
        }

        return Regex.IsMatch(slug, @"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])$") ? "account-" + slug : slug;
    }

    private sealed record SnapshotFile(string Path, AntigravityAccount Account);
}
