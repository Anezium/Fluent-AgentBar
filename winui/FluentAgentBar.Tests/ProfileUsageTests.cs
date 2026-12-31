using Xunit;

namespace FluentAgentBar.Tests;

public sealed class ProfileUsageTests
{
    [Fact]
    public void InitialRows_DoNotInventPlansOrQuotaWhileLoading()
    {
        var config = new AppConfig
        {
            Profiles = [
                new() { Provider = "claude", Label = "One", Enabled = true },
                new() { Provider = "gemini", Label = "Two", Enabled = true },
                new() { Provider = "codex", Label = "Hidden", Enabled = false }
            ]
        };
        var rows = MockUsageData.CreateProviders(config).SelectMany(provider => provider.Profiles).ToList();
        Assert.Equal(["One", "Two"], rows.Select(row => row.Label));
        Assert.All(rows, row =>
        {
            Assert.False(row.IsAvailable);
            Assert.Equal("--", row.RemainingText);
            Assert.Empty(row.Plan);
            Assert.Contains("Checking", row.UsageStatusText);
        });
    }

    [Fact]
    public void CachedReading_ShowsOnlyItsFreshnessHint()
    {
        ProfileUsage row = new("Main", "", "Max", 80, 60, true, default)
        {
            StatusHint = "Old sign-in warning",
            CachedUsageHint = "Last read 17:00"
        };
        Assert.Equal("Last read 17:00", row.UsageStatusText);
    }

    [Fact]
    public void GeminiSelection_IsIndependentOfQuotaAvailabilityAndCodexState()
    {
        ProfileUsage row = new("Main", "main@example.test", "", 0, 0, false, default)
        {
            Provider = "gemini", HasGeminiSelection = true, IsActiveCodexAccount = true
        };
        Assert.True(row.CanSwitchAccount);
        Assert.Equal("Switch", row.AccountSwitchText);
        ProfileUsage active = row with { IsActiveGeminiAccount = true };
        Assert.False(active.CanSwitchAccount);
        Assert.Equal("Active", active.AccountSwitchText);
        Assert.False((row with { HasGeminiSelection = false }).CanSwitchAccount);
        Assert.False((row with { Provider = "claude" }).CanSwitchAccount);
    }

    [Fact]
    public void DetailText_RedactsEmailAndDoesNotReturnRawEmail()
    {
        ProfileUsage usage = new(
            "Main",
            "person@example.com",
            "max_20x",
            80,
            60,
            true,
            MockUsageData.CodexAccentColor);

        string detail = usage.DetailText;

        Assert.Contains("Max 20x", detail);
        Assert.Contains("p", detail);
        Assert.Contains("@example.com", detail);
        Assert.DoesNotContain("person@example.com", detail);
    }

    [Fact]
    public void UsageStatusText_WhenUnavailableWithAHint_ShowsTheHint()
    {
        ProfileUsage usage = new ProfileUsage(
            "Main",
            string.Empty,
            "Update Required",
            0,
            0,
            false,
            MockUsageData.CodexAccentColor) with { StatusHint = "Run 'agy update', then refresh." };

        Assert.Equal("Run 'agy update', then refresh.", usage.UsageStatusText);
    }

    [Fact]
    public void UsageStatusText_WhenAvailable_IgnoresTheHint()
    {
        ProfileUsage usage = new ProfileUsage(
            "Main",
            string.Empty,
            "Antigravity",
            80,
            60,
            true,
            MockUsageData.CodexAccentColor) with { StatusHint = "Run 'agy update', then refresh." };

        Assert.Equal(string.Empty, usage.UsageStatusText);
    }
}
