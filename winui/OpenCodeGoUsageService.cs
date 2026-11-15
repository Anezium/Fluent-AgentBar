using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace FluentAgentBar;

// OpenCode Go quota, read with the subscription's API key (ported from
// CodexBar's OpenCodeGoUsageFetcher, API source only):
//   GET https://opencode.ai/zen/go/v1/usage   Authorization: Bearer <key>
//   -> {"usage":{"rolling":{"status":"ok","percent":4,"resetsAt":"..."},
//                "weekly":{...},"monthly":{...}}}
// "percent" is the share already used. The key is entered in Settings and kept
// in the Windows Credential Manager, keyed by the profile folder, so several
// Go subscriptions can sit side by side.
internal sealed class OpenCodeGoUsageService : IDisposable
{
    internal const string UsageUrl = "https://opencode.ai/zen/go/v1/usage";
    internal const string PlanName = "Go";

    // Go limits are dollar allowances: 5h = 20 %, weekly = 50 % of the
    // monthly one. $60 is the Go plan's monthly allowance for most models
    // (premium models have a smaller one, so they burn the percentage faster).
    internal const double MonthlyAllowanceUsd = 60;

    private const string CredentialTargetPrefix = "Fluent AgentBar/opencodego/";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<string, string?> _readApiKey;

    public OpenCodeGoUsageService()
        : this(new HttpClient(), ReadApiKey, ownsHttpClient: true)
    {
    }

    // Test seam: HTTP goes through the injected client and the key lookup is
    // replaced so tests never touch the real Credential Manager.
    internal OpenCodeGoUsageService(HttpClient httpClient, Func<string, string?> readApiKey)
        : this(httpClient, readApiKey, ownsHttpClient: false)
    {
    }

    private OpenCodeGoUsageService(HttpClient httpClient, Func<string, string?> readApiKey, bool ownsHttpClient)
    {
        _httpClient = httpClient;
        _readApiKey = readApiKey;
        _ownsHttpClient = ownsHttpClient;
    }

    internal static string? ReadApiKey(string home)
    {
        string? key = WindowsCredentialStore.ReadGenericBlob(CredentialTargetFor(home))?.Trim();
        return string.IsNullOrEmpty(key) ? null : key;
    }

    internal static bool SaveApiKey(string home, string apiKey)
    {
        return WindowsCredentialStore.WriteGenericSecret(CredentialTargetFor(home), apiKey.Trim());
    }

    internal static void DeleteApiKey(string home)
    {
        WindowsCredentialStore.DeleteGeneric(CredentialTargetFor(home));
    }

    internal static string CredentialTargetFor(string home)
    {
        string expanded = Environment.ExpandEnvironmentVariables(home ?? string.Empty);
        try
        {
            expanded = Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }

        return CredentialTargetPrefix +
            expanded.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
    }

    public async Task<ProviderUsageSnapshot> FetchAsync(string home, CancellationToken cancellationToken)
    {
        string? apiKey = _readApiKey(home);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ProviderLoginRequiredException("No OpenCode Go API key is saved for this profile.");
        }

        return await FetchWithKeyAsync(apiKey, cancellationToken);
    }

    // Also used by Settings to check a key before saving it.
    internal async Task<ProviderUsageSnapshot> FetchWithKeyAsync(string apiKey, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        using HttpRequestMessage request = new(HttpMethod.Get, UsageUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("FluentAgentBar");

        using HttpResponseMessage response = await _httpClient.SendAsync(request, timeout.Token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new ProviderLoginRequiredException("OpenCode Go rejected the API key.");
        }

        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(timeout.Token);
        return ParseUsage(json);
    }

    internal static ProviderUsageSnapshot ParseUsage(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("usage", out JsonElement usage) ||
            usage.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("OpenCode Go usage response has no usage object.");
        }

        List<ProviderQuotaWindow> windows = [];
        foreach ((string property, string label) in new[] { ("rolling", "5h"), ("weekly", "Weekly"), ("monthly", "Monthly") })
        {
            if (ParseWindow(usage, property, label) is ProviderQuotaWindow window)
            {
                windows.Add(window);
            }
        }

        if (windows.Count == 0)
        {
            Debug.WriteLine("OpenCode Go usage response carried no readable window.");
        }

        List<ProviderQuotaGroup> groups = windows.Count > 0
            ? [new ProviderQuotaGroup(string.Empty, windows, SpendNote(usage))]
            : [];
        return new ProviderUsageSnapshot(PlanName, string.Empty, groups);
    }

    // The percentages cover every client using the key, unlike the local
    // history, so they give the real spend across devices.
    internal static string? SpendNote(JsonElement usage)
    {
        List<string> parts = [];
        foreach ((string property, double share, string period) in new[] { ("weekly", 0.5, "this week"), ("monthly", 1.0, "this month") })
        {
            if (UsedPercent(usage, property) is double used)
            {
                double allowance = MonthlyAllowanceUsd * share;
                double spent = allowance * Math.Clamp(used, 0, 100) / 100;
                parts.Add($"${spent.ToString("0.00", CultureInfo.InvariantCulture)} / ${allowance.ToString("0", CultureInfo.InvariantCulture)} {period}");
            }
        }

        return parts.Count == 0 ? null : "All devices ≈ " + string.Join(" · ", parts);
    }

    private static double? UsedPercent(JsonElement usage, string property)
    {
        return usage.TryGetProperty(property, out JsonElement meter) &&
            meter.ValueKind == JsonValueKind.Object &&
            meter.TryGetProperty("percent", out JsonElement percent) &&
            percent.ValueKind == JsonValueKind.Number
                ? percent.GetDouble()
                : null;
    }

    private static ProviderQuotaWindow? ParseWindow(JsonElement usage, string property, string label)
    {
        if (!usage.TryGetProperty(property, out JsonElement meter) ||
            meter.ValueKind != JsonValueKind.Object ||
            !meter.TryGetProperty("percent", out JsonElement percentElement) ||
            percentElement.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        double usedPercent = percentElement.GetDouble();
        DateTimeOffset? resetAt = null;
        if (meter.TryGetProperty("resetsAt", out JsonElement resetElement) &&
            resetElement.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(
                resetElement.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out DateTimeOffset parsed))
        {
            resetAt = parsed;
        }

        int remaining = (int)Math.Round(100 - usedPercent, MidpointRounding.AwayFromZero);
        return new ProviderQuotaWindow(label, Math.Clamp(remaining, 0, 100), resetAt);
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
