using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace FluentAgentBar;

// agy can start Windows browser OAuth via rundll32 even in print mode.
// Only the explicit Login action gets a console or permission to launch helpers.
internal static class AntigravityProbeProcess
{
    private const uint DetachedProcess = 0x00000008;
    private const uint UnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfo = 0x00080000;
    private const uint UseStdHandles = 0x00000100;
    private const int HandleListAttribute = 0x00020002;
    private const int ChildProcessPolicyAttribute = 0x0002000E;
    private const int ChildProcessRestricted = 1;
    private const int MaxOutputChars = 1024 * 1024;

    internal static async Task<GeminiProcessResult> RunAsync(ProcessStartInfo startInfo, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using AnonymousPipeServerStream input = new(PipeDirection.Out, HandleInheritability.Inheritable);
        using AnonymousPipeServerStream output = new(PipeDirection.In, HandleInheritability.Inheritable);
        using AnonymousPipeServerStream error = new(PipeDirection.In, HandleInheritability.Inheritable);
        using ProcessSignal process = StartWithPipes(startInfo, input, output, error);
        input.Dispose(); // EOF, with no controlling terminal to fall back to.

        Task<string> stdout = ReadOutputAsync(output);
        Task<string> stderr = ReadOutputAsync(error);
        TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RegisteredWaitHandle wait = ThreadPool.RegisterWaitForSingleObject(process, (_, _) => exited.TrySetResult(),
            null, Timeout.Infinite, executeOnlyOnce: true);
        bool timedOut = false;
        try
        {
            await exited.Task.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            bool terminated = TerminateProcess(process.SafeWaitHandle, 1);
            int terminationError = Marshal.GetLastWin32Error();
            if (!terminated && !process.WaitOne(0))
            {
                throw new Win32Exception(terminationError);
            }

            await exited.Task;
        }
        finally
        {
            wait.Unregister(null);
        }

        if (!GetExitCodeProcess(process.SafeWaitHandle, out int exitCode))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return new GeminiProcessResult(exitCode, await stdout, await stderr, timedOut);
    }

    private static ProcessSignal StartWithPipes(ProcessStartInfo startInfo,
        AnonymousPipeServerStream input, AnonymousPipeServerStream output, AnonymousPipeServerStream error)
    {
        try
        {
            return Start(startInfo, input.ClientSafePipeHandle.DangerousGetHandle(),
                output.ClientSafePipeHandle.DangerousGetHandle(), error.ClientSafePipeHandle.DangerousGetHandle());
        }
        finally
        {
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
        }
    }

    private static async Task<string> ReadOutputAsync(Stream stream)
    {
        using StreamReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
        StringBuilder text = new();
        char[] buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            // Keep draining even when the diagnostic is too large to retain.
            text.Append(buffer, 0, Math.Min(read, MaxOutputChars - text.Length));
        }

        return text.ToString();
    }

    private static ProcessSignal Start(ProcessStartInfo startInfo, IntPtr stdin, IntPtr stdout, IntPtr stderr)
    {
        nuint attributeBytes = 0;
        InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attributeBytes);
        IntPtr attributes = Marshal.AllocHGlobal(checked((int)attributeBytes));
        IntPtr handles = Marshal.AllocHGlobal(3 * IntPtr.Size);
        IntPtr restriction = Marshal.AllocHGlobal(sizeof(int));
        string environment = string.Concat(startInfo.Environment.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .Select(entry => $"{entry.Key}={entry.Value}\0")) + "\0";
        IntPtr environmentBlock = Marshal.StringToHGlobalUni(environment);
        bool initialized = false;
        try
        {
            initialized = InitializeProcThreadAttributeList(attributes, 2, 0, ref attributeBytes);
            Marshal.Copy(new[] { stdin, stdout, stderr }, 0, handles, 3);
            Marshal.WriteInt32(restriction, ChildProcessRestricted);
            if (!initialized ||
                !UpdateProcThreadAttribute(attributes, 0, HandleListAttribute, handles, (nuint)(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero) ||
                !UpdateProcThreadAttribute(attributes, 0, ChildProcessPolicyAttribute, restriction, sizeof(int), IntPtr.Zero, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            StartupInfoEx startup = new()
            {
                Size = Marshal.SizeOf<StartupInfoEx>(), Flags = UseStdHandles,
                Input = stdin, Output = stdout, Error = stderr, Attributes = attributes
            };
            StringBuilder command = new(string.Join(' ', startInfo.ArgumentList.Prepend(startInfo.FileName).Select(Quote)));
            if (!CreateProcessW(startInfo.FileName, command, IntPtr.Zero, IntPtr.Zero, true,
                DetachedProcess | UnicodeEnvironment | ExtendedStartupInfo, environmentBlock, startInfo.WorkingDirectory,
                ref startup, out ProcessInformation process))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            using SafeWaitHandle thread = new(process.Thread, ownsHandle: true);
            return new ProcessSignal(process.Process);
        }
        finally
        {
            if (initialized)
            {
                DeleteProcThreadAttributeList(attributes);
            }

            Marshal.FreeHGlobal(environmentBlock);
            Marshal.FreeHGlobal(restriction);
            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(attributes);
        }
    }

    // Windows CRT argument rules: double backslashes immediately before a quote or the end.
    private static string Quote(string argument) => argument.Length > 0 &&
        !argument.Any(character => char.IsWhiteSpace(character) || character == '"')
        ? argument
        : "\"" + Regex.Replace(argument, """(\\*)("|\z)""",
            match => match.Groups[1].Value + match.Groups[1].Value +
                (match.Groups[2].Length == 0 ? "" : "\\\"")) + "\"";

    private sealed class ProcessSignal : WaitHandle
    {
        public ProcessSignal(IntPtr handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr attributes, int count, int flags, ref nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr attributes, uint flags, nint attribute,
        IntPtr value, nuint bytes, IntPtr previousValue, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string workingDirectory,
        ref StartupInfoEx startup, out ProcessInformation process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeWaitHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out int exitCode);
}
