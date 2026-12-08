using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
    private const int ErrorNotFound = 1168;

    internal static bool WriteGenericSecret(string targetName, string secret)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        byte[] blob = Encoding.UTF8.GetBytes(secret);
        try
        {
            return WriteGenericBlob(targetName, Environment.UserName, blob);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    internal static bool WriteGenericBlob(string targetName, string userName, byte[] blob)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        IntPtr blobPtr = Marshal.AllocHGlobal(blob.Length);
        IntPtr targetPtr = Marshal.StringToHGlobalUni(targetName);
        IntPtr userPtr = Marshal.StringToHGlobalUni(userName);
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
            ClearBlob(blobPtr, blob.Length);
            Marshal.FreeHGlobal(blobPtr);
            Marshal.FreeHGlobal(targetPtr);
            Marshal.FreeHGlobal(userPtr);
        }
    }

    internal static bool DeleteGeneric(string targetName) => OperatingSystem.IsWindows() &&
        (CredDeleteW(targetName, CredTypeGeneric, 0) || Marshal.GetLastWin32Error() == ErrorNotFound);

    internal static string? ReadGenericBlob(string targetName)
    {
        try
        {
            byte[]? blob = ReadGenericBlobBytes(targetName);
            if (blob is null || blob.Length == 0)
            {
                return null;
            }

            try
            {
                return DecodeBlob(blob);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(blob);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Swaps must distinguish a missing entry from a failed read before modifying it.
    internal static byte[]? ReadGenericBlobBytes(string targetName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        if (!CredReadW(targetName, CredTypeGeneric, 0, out IntPtr credentialPtr))
        {
            int error = Marshal.GetLastWin32Error();
            return error == ErrorNotFound ? null : throw new Win32Exception(error, "Could not read Windows credentials.");
        }

        Credential credential = Marshal.PtrToStructure<Credential>(credentialPtr);
        try
        {
            byte[] blob = new byte[credential.CredentialBlobSize];
            if (blob.Length > 0)
            {
                Marshal.Copy(credential.CredentialBlob, blob, 0, blob.Length);
            }

            return blob;
        }
        finally
        {
            ClearBlob(credential.CredentialBlob, checked((int)credential.CredentialBlobSize));
            CredFree(credentialPtr);
        }
    }

    internal static string DecodeBlob(byte[] blob) => Array.IndexOf(blob, (byte)0) >= 0
        ? Encoding.Unicode.GetString(blob).TrimStart('\ufeff').TrimEnd('\0')
        : Encoding.UTF8.GetString(blob).TrimStart('\ufeff');

    private static unsafe void ClearBlob(IntPtr blob, int length) =>
        CryptographicOperations.ZeroMemory(new Span<byte>(blob.ToPointer(), length));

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
