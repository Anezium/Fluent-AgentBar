using Xunit;
using Xunit.Abstractions;

namespace FluentAgentBar.Tests;

// Opt-in live sweep (FAB_LIVE_PLUGINS=1): every bundled plugin against the real
// provider with dummy credentials. Auth rejections are the expected outcome;
// "not declared", "request URL is invalid" or script errors point at the host.
public sealed class PluginLiveSmokeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task LiveDummyKeys()
    {
        if (Environment.GetEnvironmentVariable("FAB_LIVE_PLUGINS") != "1")
        {
            return;
        }

        using PluginUsageService service = new(new PluginRuntime(), (_, _) => new Dictionary<string, string>());
        foreach (PluginCatalogEntry entry in PluginCatalog.Entries)
        {
            string id = entry.Id;
            PluginDefinition definition = PluginCatalog.DefinitionFor(entry);
            Dictionary<string, string> secrets = definition.Settings
                .Where(setting => setting.Secure)
                .ToDictionary(setting => setting.Key, _ => "dummy-key-1234567890");
            if (entry.UsesCookies)
            {
                secrets[PluginUsageService.CookieHeaderKey] =
                    "session=dummy-cookie-1234567890; ory_session_dummy=dummy-1234567890; csrftoken=dummy-csrf";
            }

            Dictionary<string, string> settings = id == "devin"
                ? new() { ["DEVIN_ORGANIZATION"] = "org_dummy1234567890" }
                : [];
            DateTime start = DateTime.UtcNow;
            string outcome;
            try
            {
                ProviderUsageSnapshot snapshot = await service.FetchWithInputsAsync(
                    entry, settings, secrets, null, CancellationToken.None);
                outcome = "OK " + string.Join(" | ", snapshot.Groups.Select(group => group.Note));
            }
            catch (Exception ex)
            {
                outcome = $"{ex.GetType().Name}: {ex.Message}";
            }

            output.WriteLine($"{id,-12} {(DateTime.UtcNow - start).TotalSeconds,5:0.0}s {outcome}");
        }
    }
}
