using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace FluentAgentBar;

// Bridges a browser extension to Fluent AgentBar so cookie-based plugin
// providers get their session without the user pasting a Cookie header.
//
// The extension reads cookies for one provider's declared domains (and only
// those) and hands them here over Chrome Native Messaging: the browser launches
// this same executable with the extension's origin on the command line, speaks
// a length-prefixed JSON protocol over stdio, and the process exits. No network
// socket is opened, and Chrome only lets the one pinned extension connect.
internal static class BrowserBridge
{
    // The extension's ID is pinned by the public "key" baked into its manifest
    // (browser-extension/manifest.json), so this allow-list is stable whether
    // it is loaded unpacked or packed.
    internal const string ExtensionId = "gdofhlgbckkgjcbmiiilbodaiimmcdic";
    internal const string HostName = "com.anezium.fluentagentbar";

    // Chromium-family browsers that read native-messaging hosts from HKCU.
    // Helium (by imput) uses the plain "Chromium" hive.
    private static readonly string[] RegistryHives =
    [
        @"Software\Chromium\NativeMessagingHosts",
        @"Software\Google\Chrome\NativeMessagingHosts",
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts",
        @"Software\Microsoft\Edge\NativeMessagingHosts",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    // True when the process was launched by a browser as the native host (the
    // extension origin is on the command line). The caller must then stop: no
    // UI is started.
    internal static bool TryRunNativeHost(string[] args)
    {
        if (!args.Any(arg => arg.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        bool allowed = args.Any(arg =>
            arg.StartsWith($"chrome-extension://{ExtensionId}/", StringComparison.OrdinalIgnoreCase));
        Diag($"enter host, allowed={allowed}");
        try
        {
            using Stream input = Console.OpenStandardInput();
            using Stream output = Console.OpenStandardOutput();
            Diag("streams opened");
            while (TryReadMessage(input, out string requestJson))
            {
                // Request/response bodies can carry a cookie header, so only the
                // phase is logged, never the content.
                Diag("request received");
                string responseJson = allowed
                    ? Handle(requestJson)
                    : Error("This extension is not authorized.");
                WriteMessage(output, responseJson);
                if (!allowed)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(AppConfigStore.ConfigDirectory, "browser-bridge.log"),
                    $"[{DateTimeOffset.Now:O}] {ex}{Environment.NewLine}");
            }
            catch
            {
            }
        }

        Diag("exit host");
        return true;
    }

    private static void Diag(string message)
    {
        if (Environment.GetEnvironmentVariable("FAB_BRIDGE_DIAG") != "1")
        {
            return;
        }

        try
        {
            File.AppendAllText(
                Path.Combine(AppConfigStore.ConfigDirectory, "browser-bridge-diag.log"),
                $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    internal static string Handle(string requestJson)
    {
        JsonElement request;
        try
        {
            using JsonDocument document = JsonDocument.Parse(requestJson);
            request = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Error("Malformed request.");
        }

        string type = request.TryGetProperty("type", out JsonElement typeElement) && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString()!
            : string.Empty;

        return type switch
        {
            "hello" => ProvidersResponse(),
            "localStorage" => SaveLocalStorage(request),
            "cookies" => SaveCookies(request),
            _ => Error($"Unknown request '{type}'.")
        };
    }

    // The cookie providers the user actually has a profile for, with the exact
    // domains the extension may read. Providers without a profile are omitted so
    // the popup only offers what can be saved.
    private static string ProvidersResponse()
    {
        AppConfig config = AppConfigStore.Load();
        List<object> providers = [];
        foreach (PluginCatalogEntry entry in PluginCatalog.Entries.Where(entry => entry.UsesCookies))
        {
            int profileCount = config.Profiles.Count(profile =>
                profile.Enabled && AppConfigStore.IsProvider(profile, PluginCatalog.ProviderIdFor(entry)));
            if (profileCount == 0)
            {
                continue;
            }

            IReadOnlyList<string> domains = CookieDomains(entry);
            if (domains.Count == 0)
            {
                continue;
            }

            providers.Add(new { id = entry.Id, name = entry.Name, kind = "cookies", domains, profiles = profileCount });
        }

        // Providers whose session lives in the site's localStorage (read on an
        // open tab of that site), not in cookies.
        int devinProfiles = config.Profiles.Count(profile =>
            profile.Enabled && AppConfigStore.IsProvider(profile, PluginCatalog.IdPrefix + "devin"));
        if (devinProfiles > 0)
        {
            providers.Add(new
            {
                id = "devin",
                name = "Devin",
                kind = "localStorage",
                domains = new[] { DevinSessionParser.Origin },
                keyPattern = DevinKeyPattern,
                profiles = devinProfiles
            });
        }

        return JsonSerializer.Serialize(new { type = "providers", providers }, JsonOptions);
    }

    private static string SaveCookies(JsonElement request)
    {
        string? providerId = request.TryGetProperty("provider", out JsonElement providerElement) && providerElement.ValueKind == JsonValueKind.String
            ? providerElement.GetString()
            : null;
        string? header = request.TryGetProperty("header", out JsonElement headerElement) && headerElement.ValueKind == JsonValueKind.String
            ? headerElement.GetString()
            : null;

        PluginCatalogEntry? entry = PluginCatalog.Find(providerId);
        if (entry is null || !entry.UsesCookies)
        {
            return Error("Unknown cookie provider.");
        }

        if (string.IsNullOrWhiteSpace(header))
        {
            return Error("No cookies were found. Sign in to the site first.");
        }

        AppConfig config = AppConfigStore.Load();
        List<ProfileConfig> profiles = config.Profiles
            .Where(profile => profile.Enabled && AppConfigStore.IsProvider(profile, PluginCatalog.ProviderIdFor(entry)))
            .ToList();
        if (profiles.Count == 0)
        {
            return Error($"Add a {entry.Name} profile in Fluent AgentBar first.");
        }

        int saved = 0;
        foreach (ProfileConfig profile in profiles)
        {
            Dictionary<string, string> secrets = new(
                PluginUsageService.ReadSecrets(entry.Id, profile.Home),
                StringComparer.Ordinal)
            {
                [PluginUsageService.CookieHeaderKey] = header.Trim()
            };
            if (PluginUsageService.SaveSecrets(entry.Id, profile.Home, secrets))
            {
                saved++;
            }
        }

        if (saved == 0)
        {
            return Error("Windows Credential Manager refused to store the cookies.");
        }

        // Nudge the running app (if any) to refresh now: it watches config.json.
        try
        {
            AppConfigStore.Save(config);
        }
        catch (Exception)
        {
            // A refresh on the next cycle still picks the cookies up.
        }

        return JsonSerializer.Serialize(new { type = "saved", provider = entry.Id, profiles = saved }, JsonOptions);
    }

    // Mirrors DevinSessionParser.IsRelevantKey so the page only hands over the
    // session and organization keys; the host filters again on receipt.
    private const string DevinKeyPattern =
        "auth1_session$|auth0spajs@@::|last-internal-org-for-external-org-v1-|-org_name-|org[-_][A-Za-z0-9]{8,}";

    private static string SaveLocalStorage(JsonElement request)
    {
        string? providerId = request.TryGetProperty("provider", out JsonElement providerElement) && providerElement.ValueKind == JsonValueKind.String
            ? providerElement.GetString()
            : null;
        if (!string.Equals(providerId, "devin", StringComparison.Ordinal))
        {
            return Error("Unknown localStorage provider.");
        }

        Dictionary<string, string> entries = new(StringComparer.Ordinal);
        if (request.TryGetProperty("entries", out JsonElement entriesElement) && entriesElement.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in entriesElement.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.String && DevinSessionParser.IsRelevantKey(entry.Name))
                {
                    entries[entry.Name] = entry.Value.GetString()!;
                }
            }
        }

        if (DevinSessionParser.Parse(entries) is not { } session)
        {
            return Error("No Devin session found on app.devin.ai. Sign in there, open Usage & Limits, then click Send again.");
        }

        AppConfig config = AppConfigStore.Load();
        List<ProfileConfig> profiles = config.Profiles
            .Where(profile => profile.Enabled && AppConfigStore.IsProvider(profile, PluginCatalog.IdPrefix + "devin"))
            .ToList();
        if (profiles.Count == 0)
        {
            return Error("Add a Devin profile in Fluent AgentBar first.");
        }

        string candidatesJson = JsonSerializer.Serialize(
            session.Candidates.Select(candidate => new { slug = candidate.Slug, id = candidate.InternalId }),
            JsonOptions);
        HashSet<string> detectedIds = session.Candidates
            .Select(candidate => candidate.InternalId)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        int saved = 0;
        foreach (ProfileConfig profile in profiles)
        {
            Dictionary<string, string> secrets = new(PluginUsageService.ReadSecrets("devin", profile.Home), StringComparer.Ordinal)
            {
                ["DEVIN_BEARER_TOKEN"] = session.Token
            };
            if (!PluginUsageService.SaveSecrets("devin", profile.Home, secrets))
            {
                continue;
            }

            profile.Settings ??= [];
            profile.Settings["DEVIN_ORG_CANDIDATES"] = candidatesJson;
            // Organization is the user's manual override. An ID that an earlier
            // bridge version detected and stored there is dropped so the full
            // candidate list decides.
            if (profile.Settings.TryGetValue("DEVIN_ORGANIZATION", out string? existing) && detectedIds.Contains(existing.Trim()))
            {
                profile.Settings.Remove("DEVIN_ORGANIZATION");
            }

            saved++;
        }

        if (saved == 0)
        {
            return Error("Windows Credential Manager refused to store the Devin session.");
        }

        AppConfigStore.Save(config);
        return JsonSerializer.Serialize(
            new
            {
                type = "saved",
                provider = "devin",
                profiles = saved,
                organizations = session.Candidates.Select(candidate => candidate.Slug ?? candidate.InternalId).ToArray()
            },
            JsonOptions);
    }

    private static IReadOnlyList<string> CookieDomains(PluginCatalogEntry entry)
    {
        try
        {
            return PluginCatalog.DefinitionFor(entry).CookieDomains;
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static string Error(string message)
    {
        return JsonSerializer.Serialize(new { type = "error", message }, JsonOptions);
    }

    internal static bool TryReadMessage(Stream input, out string json)
    {
        json = string.Empty;
        byte[] lengthBytes = new byte[4];
        if (!ReadExact(input, lengthBytes))
        {
            return false;
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(lengthBytes);
        if (length == 0 || length > 64 * 1024 * 1024)
        {
            return false;
        }

        byte[] payload = new byte[length];
        if (!ReadExact(input, payload))
        {
            return false;
        }

        json = Encoding.UTF8.GetString(payload);
        return true;
    }

    private static bool ReadExact(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    internal static void WriteMessage(Stream output, string json)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        byte[] lengthBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lengthBytes, (uint)payload.Length);
        output.Write(lengthBytes);
        output.Write(payload);
        output.Flush();
    }

    // Registers this executable as the native-messaging host so the browser
    // extension can reach it. Writes the host manifest next to the config and
    // points every Chromium-family hive at it.
    internal static void InstallHost()
    {
        string exePath = Environment.ProcessPath ?? throw new InvalidOperationException("No executable path.");
        string directory = Path.Combine(AppConfigStore.ConfigDirectory, "native-messaging");
        Directory.CreateDirectory(directory);
        string manifestPath = Path.Combine(directory, HostName + ".json");

        var manifest = new
        {
            name = HostName,
            description = "Fluent AgentBar browser cookie bridge",
            path = exePath,
            type = "stdio",
            allowed_origins = new[] { $"chrome-extension://{ExtensionId}/" }
        };
        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

        foreach (string hive in RegistryHives)
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey($@"{hive}\{HostName}");
            key.SetValue(null, manifestPath);
        }
    }

    internal static bool IsHostInstalled()
    {
        string manifestPath = Path.Combine(AppConfigStore.ConfigDirectory, "native-messaging", HostName + ".json");
        if (!File.Exists(manifestPath))
        {
            return false;
        }

        using RegistryKey? key = Registry.CurrentUser.OpenSubKey($@"Software\Chromium\NativeMessagingHosts\{HostName}");
        return key?.GetValue(null) as string == manifestPath;
    }
}
