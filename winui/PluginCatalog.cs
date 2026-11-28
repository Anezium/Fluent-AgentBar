using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentAgentBar;

internal sealed record PluginIcon(string ViewBox, string Data);

// One bundled CodexBar plugin, with the presentation metadata CodexBar keeps
// in its Swift descriptors (see tools/import-codexbar-plugins.py).
internal sealed record PluginCatalogEntry(
    string Id,
    string Script,
    string Name,
    string? SessionLabel,
    string? WeeklyLabel,
    string? OpusLabel,
    string? DashboardUrl,
    string? Color,
    bool BalanceOnly,
    bool UsesCookies,
    PluginIcon? Icon,
    // Values CodexBar's Swift side fills before the script runs (default endpoints).
    IReadOnlyDictionary<string, string>? SettingDefaults = null);

internal static class PluginCatalog
{
    private const string ResourcePrefix = "Plugins/";
    private static readonly Assembly ResourceAssembly = typeof(PluginCatalog).Assembly;
    private static readonly Lazy<IReadOnlyList<PluginCatalogEntry>> LazyEntries = new(LoadEntries);
    private static readonly Lazy<string> LazyPrelude = new(() => ReadResource("provider-plugin-prelude.js"));
    private static readonly ConcurrentDictionary<string, PluginDefinition> Definitions = new(StringComparer.Ordinal);

    // Provider ids are namespaced so they can never collide with the native
    // providers ("plugin.openrouter" next to "codex", "claude", ...).
    internal const string IdPrefix = "plugin.";

    internal static IReadOnlyList<PluginCatalogEntry> Entries => LazyEntries.Value;

    internal static string ProviderIdFor(PluginCatalogEntry entry) => IdPrefix + entry.Id;

    internal static IEnumerable<string> ProviderIds => Entries.Select(ProviderIdFor);

    internal static PluginCatalogEntry? Find(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return null;
        }

        string trimmed = providerId.Trim();
        string id = trimmed.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[IdPrefix.Length..]
            : trimmed;
        return Entries.FirstOrDefault(entry => string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase)) ??
            Entries.FirstOrDefault(entry => string.Equals(
                entry.Name.Replace(" ", string.Empty, StringComparison.Ordinal),
                trimmed.Replace(" ", string.Empty, StringComparison.Ordinal),
                StringComparison.OrdinalIgnoreCase));
    }

    internal static string ReadPrelude() => LazyPrelude.Value;

    internal static string ReadScript(PluginCatalogEntry entry) => ReadResource("scripts/" + entry.Script);

    internal static PluginDefinition DefinitionFor(PluginCatalogEntry entry)
    {
        return Definitions.GetOrAdd(entry.Id, _ => PluginRuntime.LoadDefinition(ReadScript(entry)));
    }

    private static IReadOnlyList<PluginCatalogEntry> LoadEntries()
    {
        string json = ReadResource("catalog.json");
        return JsonSerializer.Deserialize<List<PluginCatalogEntry>>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString
        }) ?? [];
    }

    private static string ReadResource(string name)
    {
        // RecursiveDir keeps Windows separators in the logical name.
        string wanted = ResourcePrefix + name;
        string? resource = ResourceAssembly.GetManifestResourceNames()
            .FirstOrDefault(candidate => string.Equals(
                candidate.Replace('\\', '/'),
                wanted,
                StringComparison.OrdinalIgnoreCase));
        if (resource is null)
        {
            throw new FileNotFoundException($"Bundled plugin resource '{name}' is missing.");
        }

        using Stream stream = ResourceAssembly.GetManifestResourceStream(resource)!;
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }
}
