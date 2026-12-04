using System.Diagnostics;
using Xunit;

namespace FluentAgentBar.Tests;

public sealed class AntigravityProbeProcessTests
{
    [Fact]
    public async Task RunAsync_PreservesPipesAndEnvironmentButWindowsBlocksChildProcesses()
    {
        Assert.True(File.Exists(Path.Combine(Environment.SystemDirectory, "whoami.exe")));
        ProcessStartInfo start = Command(
            "echo %FAB_TEST_PROBE% & echo stderr works 1>&2 & " +
            "whoami.exe & if errorlevel 1 (exit /b 31) else (exit /b 7)");
        start.Environment["FAB_TEST_PROBE"] = "stdout works";
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));

        GeminiProcessResult result = await AntigravityProbeProcess.RunAsync(start, deadline.Token);

        Assert.False(result.TimedOut);
        Assert.Equal(31, result.ExitCode);
        Assert.Equal("stdout works", result.StandardOutput.Trim());
        Assert.StartsWith("stderr works", result.StandardError);
    }

    [Fact]
    public async Task RunAsync_TimeoutStopsTheProcessAndRetainsItsDiagnostic()
    {
        ProcessStartInfo start = Command("echo Authentication required 1>&2 & for /l %i in (1,1,2147483647) do @rem");
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(3));

        GeminiProcessResult result = await AntigravityProbeProcess.RunAsync(start, deadline.Token);

        Assert.True(result.TimedOut);
        Assert.Equal("Authentication required", result.StandardError.Trim());
    }

    private static ProcessStartInfo Command(string expression)
    {
        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            WorkingDirectory = Environment.SystemDirectory,
            Environment = { ["PATH"] = Environment.SystemDirectory }
        };
        start.ArgumentList.Add("/d");
        start.ArgumentList.Add("/s");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add(expression);
        return start;
    }
}
