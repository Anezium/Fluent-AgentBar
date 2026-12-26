using System.Diagnostics;
using System.Text;
using Xunit;

namespace FluentAgentBar.Tests;

public sealed class T3AntigravityTests
{
    [Fact]
    public async Task UsageWithSyntheticHomeHonorsPendingAgentBarRecovery()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("fab-t3-");
        try
        {
            string home = temp.CreateSubdirectory("usage-home").FullName;
            string local = temp.CreateSubdirectory("Local").FullName;
            string roaming = temp.CreateSubdirectory("Roaming").FullName;
            Directory.CreateDirectory(Path.Combine(local, "agy", "bin"));
            File.WriteAllText(Path.Combine(local, "agy", "bin", "agy.exe"), "must never run");
            Directory.CreateDirectory(Path.Combine(roaming, "Fluent AgentBar"));
            File.WriteAllText(Path.Combine(roaming, "Fluent AgentBar", "agy-swap-restore.bin"), "pending");

            ProcessStartInfo start = new(Path.Combine(AppContext.BaseDirectory, "agy.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                ArgumentList = { "usage", "--json" }
            };
            start.Environment["USERPROFILE"] = home;
            start.Environment["HOME"] = home;
            start.Environment["LOCALAPPDATA"] = local;
            start.Environment["APPDATA"] = roaming;
            using Process launcher = Process.Start(start)!;
            await launcher.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(35));
            Assert.Equal(1, launcher.ExitCode);
            Assert.Contains("restore the active account", await launcher.StandardError.ReadToEndAsync());
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true, "acp", "--gemini-dir", @"C:\A B\T3", "--app-data-dir", "antigravity-acp")]
    [InlineData(true, "usage", "--json")]
    [InlineData(false, "acp", "--login")]
    [InlineData(false, "--version")]
    [InlineData(false)]
    public void OnlySessionsAndQuotaReportsFollowWindows(bool expected, params string[] args)
    {
        ProcessStartInfo start = new();
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        start.Environment["GEMINI_HOME"] = @"C:\A B\T3";
        start.Environment["AGY_ACP_FORCE_FILE_STORAGE"] = "1";
        start.Environment["SSH_CONNECTION"] = "127.0.0.1 0 127.0.0.1 0";
        start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";

        Assert.Equal(expected, T3Antigravity.UseWindowsSignIn(start));
        Assert.Equal(!expected, start.Environment.ContainsKey("AGY_ACP_FORCE_FILE_STORAGE"));
        Assert.Equal(!expected, start.Environment.ContainsKey("SSH_CONNECTION"));
        Assert.Equal(@"C:\A B\T3", start.Environment["GEMINI_HOME"]);
        Assert.Equal("true", start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
        Assert.Equal(args, start.ArgumentList);
    }

    [Theory]
    [InlineData(false, """{"result":{"protocolVersion":1}}""")]
    [InlineData(false, """{"params":{"sessionId":"notification"}}""")]
    [InlineData(false, """{"sessionId":""")]
    [InlineData(true, """{"result":{"sessionId":"active"}}""")]
    public async Task RelayPreservesUtf8AndSignalsOnlySessionCreation(bool created, string response)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(response + "\n{\"text\":\"à bientôt 🪟\"}\n");
        using StreamReader source = new(new MemoryStream(bytes));
        using MemoryStream destination = new();
        TaskCompletionSource ready = new();

        await T3Antigravity.RelayAsync(source, destination, ready);

        Assert.Equal(created, ready.Task.IsCompletedSuccessfully);
        Assert.Equal(bytes, destination.ToArray());
    }
}
