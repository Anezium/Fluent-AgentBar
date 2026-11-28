using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FluentAgentBar;

// Usage for the CodexBar plugin providers. Secrets (API keys, manual cookie
// values and the pasted Cookie header) are kept as one JSON blob per profile
// in the Windows Credential Manager; plain settings live in the profile's
// config entry.
internal sealed class PluginUsageService : IDisposable
{
    internal const string CookieHeaderKey = "__cookieHeader";
    private const string CredentialTargetPrefix = "Fluent AgentBar/plugin/";

    private readonly PluginRuntime _runtime;
    private readonly Func<string, string, IReadOnlyDictionary<string, string>> _readSecrets;

    public PluginUsageService()
        : this(new PluginRuntime(), ReadSecrets)
    {
    }

    internal PluginUsageService(PluginRuntime runtime, Func<string, string, IReadOnlyDictionary<string, string>> readSecrets)
    {
        _runtime = runtime;
        _readSecrets = readSecrets;
    }

    public void Dispose()
    {
        _runtime.Dispose();
    }

    public async Task<ProviderUsageSnapshot> FetchAsync(ProfileConfig profile, CancellationToken cancellationToken)
    {
        PluginCatalogEntry entry = PluginCatalog.Find(profile.Provider)
            ?? throw new InvalidOperationException($"Unknown plugin provider '{profile.Provider}'.");
        IReadOnlyDictionary<string, string> secrets = _readSecrets(entry.Id, profile.Home);
        IReadOnlyDictionary<string, string> settings = profile.Settings ?? new Dictionary<string, string>();
        return await FetchWithInputsAsync(entry, settings, secrets, new FilePluginStorage(entry.Id, profile.Home), cancellationToken);
    }

    // Also used by Settings to check credentials before saving them.
    internal async Task<ProviderUsageSnapshot> FetchWithInputsAsync(
        PluginCatalogEntry entry,
        IReadOnlyDictionary<string, string> settings,
        IReadOnlyDictionary<string, string> secrets,
        IPluginStorage? storage,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> pluginSecrets = secrets
            .Where(pair => pair.Key != CookieHeaderKey)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        secrets.TryGetValue(CookieHeaderKey, out string? cookieHeader);
        Dictionary<string, string> effectiveSettings = new(entry.SettingDefaults ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        foreach ((string key, string value) in settings)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                effectiveSettings[key] = value;
            }
        }

        PluginInputs inputs = new(effectiveSettings, pluginSecrets, cookieHeader, storage);

        string json;
        try
        {
            json = await _runtime.FetchJsonAsync(PluginCatalog.ReadScript(entry), inputs, cancellationToken);
        }
        catch (PluginFailureException ex) when (ex.IsCredentialProblem)
        {
            throw new ProviderLoginRequiredException(ex.Message, ex);
        }
        catch (PluginFailureException ex)
        {
            throw new ProviderStatusException(ex.Message, ex);
        }

        return PluginSnapshotMapper.Map(json, entry);
    }

    internal static string CredentialTargetFor(string pluginId, string home)
    {
        return CredentialTargetPrefix + pluginId + "/" + OpenCodeGoUsageService.CredentialTargetFor(home)
            .Replace("Fluent AgentBar/opencodego/", string.Empty, StringComparison.Ordinal);
    }

    internal static IReadOnlyDictionary<string, string> ReadSecrets(string pluginId, string home)
    {
        string? blob = WindowsCredentialStore.ReadGenericBlob(CredentialTargetFor(pluginId, home));
        if (string.IsNullOrWhiteSpace(blob))
        {
            return new Dictionary<string, string>();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(blob) ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    internal static bool SaveSecrets(string pluginId, string home, IReadOnlyDictionary<string, string> secrets)
    {
        Dictionary<string, string> kept = secrets
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value.Trim());
        if (kept.Count == 0)
        {
            WindowsCredentialStore.DeleteGeneric(CredentialTargetFor(pluginId, home));
            return true;
        }

        return WindowsCredentialStore.WriteGenericSecret(CredentialTargetFor(pluginId, home), JsonSerializer.Serialize(kept));
    }

    internal static void DeleteSecrets(string pluginId, string home)
    {
        WindowsCredentialStore.DeleteGeneric(CredentialTargetFor(pluginId, home));
        FilePluginStorage.Delete(pluginId, home);
    }
}

// Shown as "Usage unavailable" with the plugin's own message as the hint.
internal sealed class ProviderStatusException : Exception
{
    public ProviderStatusException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

// ctx.storage for plugins that declare persistent-storage: a small JSON map
// per provider profile under %LOCALAPPDATA%.
internal sealed class FilePluginStorage : IPluginStorage
{
    private readonly string _path;

    public FilePluginStorage(string pluginId, string home)
    {
        _path = PathFor(pluginId, home);
    }

    internal static string PathFor(string pluginId, string home)
    {
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(PluginUsageService.CredentialTargetFor(pluginId, home))))[..16];
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Fluent AgentBar",
            "plugin-storage",
            $"{pluginId}-{key}.json");
    }

    internal static void Delete(string pluginId, string home)
    {
        try
        {
            File.Delete(PathFor(pluginId, home));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public string? Get(string key) => Load().TryGetValue(key, out string? value) ? value : null;

    public void Set(string key, string value)
    {
        Dictionary<string, string> values = Load();
        values[key] = value;
        Save(values);
    }

    public void Remove(string key)
    {
        Dictionary<string, string> values = Load();
        if (values.Remove(key))
        {
            Save(values);
        }
    }

    private Dictionary<string, string> Load()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_path)) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void Save(Dictionary<string, string> values)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, JsonSerializer.Serialize(values));
    }
}

// Maps a plugin's CodexBarUsageSnapshot onto the provider-neutral snapshot:
// rate windows become quota bars (remaining = 100 - used), money becomes a
// note, and detail sections become extra note-only groups.
internal static class PluginSnapshotMapper
{
    internal static ProviderUsageSnapshot Map(string json, PluginCatalogEntry entry)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("usage", out JsonElement usage) &&
            usage.ValueKind == JsonValueKind.Object)
        {
            root = usage;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ProviderStatusException(
                $"{entry.Name} returned no usage.",
                new FormatException("Plugin result is not an object."));
        }

        List<ProviderQuotaWindow> windows = [];
        List<string> notes = [];
        foreach (string name in new[] { "primary", "secondary", "tertiary" })
        {
            if (root.TryGetProperty(name, out JsonElement described) && Text(described, "resetDescription") is string description)
            {
                notes.Add(description);
            }
        }

        AddWindow(windows, root, "primary", entry.SessionLabel ?? "Usage");
        AddWindow(windows, root, "secondary", entry.WeeklyLabel ?? "Secondary");
        AddWindow(windows, root, "tertiary", entry.OpusLabel ?? "Tertiary");
        if (root.TryGetProperty("extraWindows", out JsonElement extras) && extras.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement extra in extras.EnumerateArray())
            {
                if (extra.ValueKind != JsonValueKind.Object ||
                    (extra.TryGetProperty("usageKnown", out JsonElement known) && known.ValueKind == JsonValueKind.False))
                {
                    continue;
                }

                JsonElement window = extra.TryGetProperty("window", out JsonElement nested) && nested.ValueKind == JsonValueKind.Object
                    ? nested
                    : extra;
                if (ToWindow(window, Text(extra, "title") ?? Text(extra, "id") ?? "Usage") is { } mapped)
                {
                    windows.Add(mapped);
                }
            }
        }

        // Balance-only plugins use the primary window as a status flag
        // (0 or 100 %); CodexBar draws their bar from the spend limit.
        if (entry.BalanceOnly)
        {
            windows.Clear();
        }

        if (root.TryGetProperty("cost", out JsonElement cost) && cost.ValueKind == JsonValueKind.Object)
        {
            if (CostNote(cost) is string costText)
            {
                notes.Add(costText);
            }

            // Balance-style plugins report money only; a spend against a
            // limit still reads as a bar.
            if (windows.Count == 0 &&
                Number(cost, "used") is double used &&
                Number(cost, "limit") is double limit && limit > 0)
            {
                windows.Add(new ProviderQuotaWindow(
                    Text(cost, "period") ?? entry.SessionLabel ?? "Budget",
                    RemainingPercent(PluginRuntime.Percent(used, limit)),
                    Date(cost, "resetsAt")));
            }
        }

        List<ProviderQuotaGroup> groups = [];
        string? note = notes.Count == 0 ? null : string.Join(" · ", notes.Distinct(StringComparer.Ordinal));
        if (windows.Count > 0 || note is not null)
        {
            groups.Add(new ProviderQuotaGroup(string.Empty, windows) { Note = note });
        }

        if (root.TryGetProperty("details", out JsonElement details) && details.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement section in details.EnumerateArray())
            {
                List<ProviderDetailRow> rows = DetailRows(section);
                if (rows.Count == 0)
                {
                    continue;
                }

                groups.Add(new ProviderQuotaGroup(Text(section, "title") ?? string.Empty, []) { Rows = rows });
            }
        }

        string plan = string.Empty;
        string email = string.Empty;
        if (root.TryGetProperty("identity", out JsonElement identity) && identity.ValueKind == JsonValueKind.Object)
        {
            string? organization = Text(identity, "organization");
            plan = Text(identity, "loginMethod") ??
                (organization is not null && !LooksLikeIdentifier(organization) ? organization : null) ??
                string.Empty;
            email = Text(identity, "email") ?? string.Empty;
        }

        if (groups.Count == 0)
        {
            groups.Add(new ProviderQuotaGroup(string.Empty, []) { Note = "No usage reported yet." });
        }

        (IReadOnlyList<ProviderDailyUsage> daily, string currencySymbol) = DailyUsage(root);
        return new ProviderUsageSnapshot(plan, email, groups) { Daily = daily, CurrencySymbol = currencySymbol };
    }

    // Opaque account/organization IDs ("org_7340f73a…", hex) are not a plan.
    private static bool LooksLikeIdentifier(string value)
    {
        return System.Text.RegularExpressions.Regex.IsMatch(value, "^(org[-_])?[0-9A-Za-z]{16,}$") &&
            value.Any(char.IsDigit);
    }

    private static List<ProviderDetailRow> DetailRows(JsonElement section)
    {
        List<ProviderDetailRow> rows = [];
        if (section.ValueKind != JsonValueKind.Object ||
            !section.TryGetProperty("rows", out JsonElement items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return rows;
        }

        foreach (JsonElement row in items.EnumerateArray())
        {
            if (Text(row, "label") is string label && Text(row, "value") is string value)
            {
                string? secondary = Text(row, "secondaryValue");
                rows.Add(new ProviderDetailRow(label, secondary is null ? value : $"{value} ({secondary})"));
            }

            if (rows.Count == 8)
            {
                break;
            }
        }

        return rows;
    }

    // CodexBar's costUsage (exact provider-reported daily spend) summed per
    // day; the chart shows the last seven days ending at windowEnd/today.
    private static (IReadOnlyList<ProviderDailyUsage> Daily, string Symbol) DailyUsage(JsonElement root)
    {
        if (!root.TryGetProperty("costUsage", out JsonElement usage) ||
            usage.ValueKind != JsonValueKind.Object ||
            !usage.TryGetProperty("entries", out JsonElement entries) ||
            entries.ValueKind != JsonValueKind.Array)
        {
            return ([], "$");
        }

        Dictionary<DateTime, (long Input, long Output, long Cached, double Cost)> days = [];
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            if (Text(entry, "date") is not string dateText ||
                !DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date))
            {
                continue;
            }

            long input = (long)(Number(entry, "inputTokens") ?? 0);
            long output = (long)(Number(entry, "outputTokens") ?? 0);
            long cached = (long)(Number(entry, "cachedTokens") ?? 0);
            double cost = Number(entry, "cost") ?? 0;
            days.TryGetValue(date, out var day);
            days[date] = (day.Input + input, day.Output + output, day.Cached + cached, day.Cost + cost);
        }

        if (days.Count == 0)
        {
            return ([], "$");
        }

        DateTime end = Text(usage, "windowEnd") is string endText &&
            DateTime.TryParseExact(endText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsedEnd)
                ? parsedEnd
                : DateTime.Today;
        if (end > DateTime.Today)
        {
            end = DateTime.Today;
        }

        List<ProviderDailyUsage> daily = [];
        for (int offset = 6; offset >= 0; offset--)
        {
            DateTime date = end.AddDays(-offset);
            days.TryGetValue(date, out var day);
            daily.Add(new ProviderDailyUsage(date, day.Input, day.Output, day.Cached, day.Cost));
        }

        return (daily, PluginRuntime.CurrencySymbol(Text(usage, "currency") ?? "USD"));
    }

    private static void AddWindow(List<ProviderQuotaWindow> windows, JsonElement root, string name, string fallbackLabel)
    {
        if (root.TryGetProperty(name, out JsonElement window) &&
            window.ValueKind == JsonValueKind.Object &&
            ToWindow(window, fallbackLabel) is { } mapped)
        {
            windows.Add(mapped);
        }
    }

    private static ProviderQuotaWindow? ToWindow(JsonElement window, string fallbackLabel)
    {
        if (Number(window, "usedPercent") is not double used)
        {
            return null;
        }

        return new ProviderQuotaWindow(
            Text(window, "title") ?? fallbackLabel,
            RemainingPercent(used),
            Date(window, "resetsAt"));
    }

    private static int RemainingPercent(double usedPercent)
    {
        return (int)Math.Round(Math.Clamp(100 - usedPercent, 0, 100), MidpointRounding.AwayFromZero);
    }

    private static string? CostNote(JsonElement cost)
    {
        string currency = Text(cost, "currency") ?? "USD";
        string? period = Text(cost, "period");
        if (Number(cost, "balance") is double balance)
        {
            return $"Balance {PluginRuntime.FormatCurrency(balance, currency)}";
        }

        if (Number(cost, "used") is not double used)
        {
            return null;
        }

        string spent = PluginRuntime.FormatCurrency(used, currency);
        string text = Number(cost, "limit") is double limit && limit > 0
            ? $"{spent} of {PluginRuntime.FormatCurrency(limit, currency)}"
            : $"{spent} spent";
        return period is null ? text : $"{text} · {period}";
    }

    private static string? Text(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out JsonElement value) &&
            value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()!.Trim()
                : null;
    }

    private static double? Number(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out JsonElement value) &&
            value.ValueKind == JsonValueKind.Number &&
            double.IsFinite(value.GetDouble())
                ? value.GetDouble()
                : null;
    }

    private static DateTimeOffset? Date(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed))
        {
            return parsed;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds((long)value.GetDouble());
        }

        return null;
    }
}
