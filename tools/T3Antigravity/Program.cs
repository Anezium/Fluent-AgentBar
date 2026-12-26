using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FluentAgentBar;

// T3's optional Antigravity binary path. Keep ACP data inside T3's profile, but
// let the real CLI resolve its Google account through Windows Credential Manager.
internal static class T3Antigravity
{
    private static int Main(string[] args)
    {
        try
        {
            string cli = Path.Combine(AppData(local: true), "agy", "bin", "agy.exe");
            if (!File.Exists(cli) || string.Equals(cli, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("Install Antigravity in its default Windows location before using the AgentBar launcher.");
                return 1;
            }

            return Run(cli, args);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Could not run the local Antigravity CLI.");
            return 1;
        }
    }

    // T3 runs usage with a synthetic USERPROFILE. The standard Windows AppData
    // variables still identify the real installation and AgentBar's restore file.
    private static string AppData(bool local)
    {
        string? path = Environment.GetEnvironmentVariable(local ? "LOCALAPPDATA" : "APPDATA");
        if (string.IsNullOrEmpty(path))
        {
            path = Environment.GetFolderPath(local ? Environment.SpecialFolder.LocalApplicationData
                : Environment.SpecialFolder.ApplicationData);
        }

        return Path.IsPathFullyQualified(path) ? path : throw new IOException("AppData unavailable.");
    }

    // Keep T3's isolated sign-in for explicit login and unrelated commands.
    internal static bool UseWindowsSignIn(ProcessStartInfo start)
    {
        if (start.ArgumentList is not (["usage", ..] or ["acp", ..]) ||
            start.ArgumentList.Contains("--login"))
        {
            return false;
        }

        start.Environment.Remove("AGY_ACP_FORCE_FILE_STORAGE");
        start.Environment.Remove("SSH_CONNECTION");
        return true;
    }

    private static int Run(string cli, string[] args)
    {
        ProcessStartInfo start = new(cli)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = new UTF8Encoding(false)
        };
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        if (!UseWindowsSignIn(start))
        {
            using Process other = Process.Start(start)!;
            other.StandardOutput.BaseStream.CopyTo(Console.OpenStandardOutput());
            other.WaitForExit();
            return other.ExitCode;
        }

        using Mutex slot = new(false, AntigravitySlot.MutexName);
        try
        {
            if (!slot.WaitOne(TimeSpan.FromSeconds(30)))
            {
                Console.Error.WriteLine("AgentBar is switching accounts. Retry after the refresh finishes.");
                return 1;
            }
        }
        catch (AbandonedMutexException) { } // We acquired it. Check the recovery journal below.

        Process child;
        Task output;
        try
        {
            string journal = Path.Combine(AppData(local: false), "Fluent AgentBar", AntigravitySlot.RestoreFile);
            if (File.Exists(journal))
            {
                Console.Error.WriteLine("Open Fluent AgentBar to restore the active account before starting Antigravity.");
                return 1;
            }

            child = Process.Start(start)!;
            if (args[0] == "acp")
            {
                // Initialization can succeed without signing in. Hold the slot through
                // session creation, but do not lock out switches for a long-lived worker.
                TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
                output = RelayAsync(child.StandardOutput, Console.OpenStandardOutput(), ready);
                Task.WaitAny([ready.Task, output], TimeSpan.FromSeconds(15));
            }
            else
            {
                output = child.StandardOutput.BaseStream.CopyToAsync(Console.OpenStandardOutput());
                if (!child.WaitForExit(60_000))
                {
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit();
                }
            }
        }
        finally
        {
            slot.ReleaseMutex();
        }

        using (child)
        {
            try
            {
                output.GetAwaiter().GetResult();
                child.WaitForExit();
                return child.ExitCode;
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                }
            }
        }
    }

    internal static async Task RelayAsync(StreamReader source, Stream destination, TaskCompletionSource ready)
    {
        // ACP uses UTF-8 JSON Lines. Never log messages or alter the protocol payload.
        using StreamWriter writer = new(destination, new UTF8Encoding(false), leaveOpen: true)
            { AutoFlush = true, NewLine = "\n" };
        while (await source.ReadLineAsync() is { } line)
        {
            await writer.WriteLineAsync(line);
            if (!ready.Task.IsCompleted && line.Contains("\"sessionId\"", StringComparison.Ordinal))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("result", out JsonElement result) &&
                        result.ValueKind == JsonValueKind.Object && result.TryGetProperty("sessionId", out _))
                    {
                        ready.TrySetResult();
                    }
                }
                catch (JsonException) { } // The ACP client handles malformed messages.
            }
        }
    }
}
