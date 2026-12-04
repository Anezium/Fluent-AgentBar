using System.Runtime.InteropServices;
using System.Text;

namespace FluentAgentBar;

// Minimal access to the Windows Credential Manager (generic credentials).
// The Antigravity CLI keeps its Google OAuth material there under the target
// "gemini:antigravity"; the app stores the API keys it is given (OpenCode Go)
// there too, so they never land in config.json.
internal static class WindowsCredentialStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;

    internal static bool WriteGenericSecret(string targetName, string secret)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        // UTF-8 so ReadGenericBlob reads it back unchanged.
        byte[] blob = Encoding.UTF8.GetBytes(secret);
        IntPtr blobPtr = Marshal.AllocHGlobal(blob.Length);
        IntPtr targetPtr = Marshal.StringToHGlobalUni(targetName);
        IntPtr userPtr = Marshal.StringToHGlobalUni(Environment.UserName);
        try
        {
            Marshal.Copy(blob, 0, blobPtr, blob.Length);
            Credential credential = new()
            {
                Type = CredTypeGeneric,
                TargetName = targetPtr,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                UserName = userPtr
            };
            return CredWriteW(ref credential, 0);
        }
        finally
        {
            Marshal.FreeHGlobal(blobPtr);
            Marshal.FreeHGlobal(targetPtr);
            Marshal.FreeHGlobal(userPtr);
        }
    }

    internal static void DeleteGeneric(string targetName)
    {
        if (OperatingSystem.IsWindows())
        {
            CredDeleteW(targetName, CredTypeGeneric, 0);
        }
    }

    internal static string? ReadGenericBlob(string targetName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        IntPtr credentialPtr = IntPtr.Zero;
        try
        {
            if (!CredReadW(targetName, CredTypeGeneric, 0, out credentialPtr) || credentialPtr == IntPtr.Zero)
            {
                return null;
            }

            Credential credential = Marshal.PtrToStructure<Credential>(credentialPtr);
            if (credential.CredentialBlobSize == 0 || credential.CredentialBlob == IntPtr.Zero)
            {
                return null;
            }

            byte[] blob = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, blob, 0, blob.Length);

            // Generic blobs are opaque bytes; the tools we read store UTF-8 JSON,
            // but PowerShell-written entries are UTF-16LE, so sniff for NULs.
            string text = Encoding.UTF8.GetString(blob);
            return text.Contains('\0') ? Encoding.Unicode.GetString(blob) : text;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (credentialPtr != IntPtr.Zero)
            {
                CredFree(credentialPtr);
            }
        }
    }

    // Detect account sign-in, replacement, or removal without copying the credential blob.
    internal static long? ReadGenericLastWritten(string targetName)
    {
        if (!OperatingSystem.IsWindows() ||
            !CredReadW(targetName, CredTypeGeneric, 0, out IntPtr credential) || credential == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var written = Marshal.PtrToStructure<Credential>(credential).LastWritten;
            return ((long)written.dwHighDateTime << 32) | (uint)written.dwLowDateTime;
        }
        finally
        {
            CredFree(credential);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string targetName, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string targetName, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr buffer);
}
