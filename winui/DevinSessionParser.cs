using System.Text.Json;
using System.Text.RegularExpressions;

namespace FluentAgentBar;

// Finds the Devin session token and organization in app.devin.ai's
// localStorage, ported from CodexBar's DevinSessionImporter (MIT). The browser
// extension reads the entries on an open app.devin.ai tab and hands them over.
internal static partial class DevinSessionParser
{
    internal const string Origin = "app.devin.ai";
    private const string ExternalOrgPrefix = "last-internal-org-for-external-org-v1-";

    internal sealed record Session(string Token, string? Organization, string? InternalOrganizationId)
    {
        // Every organization the page knows about, best first. The Devin
        // plugin tries them in turn: a stored internal ID can belong to another
        // organization than the one the session is a member of.
        public IReadOnlyList<OrganizationCandidate> Candidates { get; init; } = [];
    }

    internal sealed record OrganizationCandidate(string? Slug, string? InternalId);

    // Keys worth sending from the page: everything else in app.devin.ai's
    // localStorage stays in the browser.
    internal static bool IsRelevantKey(string key)
    {
        return key.EndsWith("auth1_session", StringComparison.Ordinal) ||
            key.Contains("auth0spajs@@::", StringComparison.Ordinal) ||
            key.Contains(ExternalOrgPrefix, StringComparison.Ordinal) ||
            key.Contains("-org_name-", StringComparison.Ordinal) ||
            OrgIdPattern().IsMatch(key);
    }

    internal static Session? Parse(IReadOnlyDictionary<string, string> rawStorage)
    {
        Dictionary<string, string> storage = rawStorage.ToDictionary(pair => pair.Key, pair => Decoded(pair.Value));
        string? token = AccessToken(storage);
        if (token is null)
        {
            return null;
        }

        (string? organization, string? internalId) = OrganizationInfo(storage);
        return new Session(token, organization, internalId) { Candidates = AllCandidates(storage, organization, internalId) };
    }

    // The value stored for Devin's Organization setting: the internal org ID
    // when known (the most direct path), else the slug.
    internal static string? OrganizationSetting(Session session)
    {
        if (session.InternalOrganizationId is string internalId)
        {
            return internalId;
        }

        return session.Organization?.StartsWith("org/", StringComparison.Ordinal) == true
            ? session.Organization["org/".Length..]
            : session.Organization;
    }

    private static string? AccessToken(Dictionary<string, string> storage)
    {
        foreach ((string key, string value) in storage.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (key.EndsWith("auth1_session", StringComparison.Ordinal) &&
                Json(value) is { ValueKind: JsonValueKind.Object } json &&
                json.TryGetProperty("token", out JsonElement token) &&
                token.ValueKind == JsonValueKind.String &&
                token.GetString()!.Trim() is { Length: > 20 } auth1 &&
                auth1.StartsWith("auth1_", StringComparison.Ordinal))
            {
                return auth1;
            }
        }

        foreach (bool auth0Only in new[] { true, false })
        {
            foreach ((string key, string value) in storage.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (auth0Only && !key.Contains("auth0spajs@@::", StringComparison.Ordinal))
                {
                    continue;
                }

                if (Json(value) is JsonElement json && FindAccessToken(json) is string found)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static string? FindAccessToken(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (string name in new[] { "access_token", "accessToken" })
            {
                if (element.TryGetProperty(name, out JsonElement value) &&
                    value.ValueKind == JsonValueKind.String &&
                    LooksLikeToken(value.GetString()!))
                {
                    return value.GetString()!.Trim();
                }
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (FindAccessToken(property.Value) is string nested)
                {
                    return nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (FindAccessToken(item) is string nested)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static bool LooksLikeToken(string raw)
    {
        string value = raw.Trim();
        return value.Length > 20 && (value.StartsWith("eyJ", StringComparison.Ordinal) || value.Contains('.'));
    }

    private static (string? Organization, string? InternalId) OrganizationInfo(Dictionary<string, string> storage)
    {
        string? firstInternalId = null;
        foreach ((string key, string value) in storage.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            int index = key.IndexOf(ExternalOrgPrefix, StringComparison.Ordinal);
            if (index < 0)
            {
                continue;
            }

            string slug = key[(index + ExternalOrgPrefix.Length)..];
            string? internalId = CleanedOrgId(value);
            firstInternalId ??= internalId;
            if (slug != "null" && slug.Length > 0)
            {
                return ($"org/{slug}", internalId);
            }
        }

        // Records that carry a slug and/or internal ID (and keys that embed them).
        (string? Slug, string? InternalId)? best = null;
        foreach ((string key, string value) in storage.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            string? keySlug = null;
            int nameIndex = key.IndexOf("-org_name-", StringComparison.Ordinal);
            if (nameIndex >= 0)
            {
                keySlug = CleanedSlug(key[(nameIndex + "-org_name-".Length)..]);
            }

            Match keyId = OrgIdPattern().Match(key);
            string? keyInternalId = keyId.Success ? CleanedOrgId(keyId.Value) : null;

            List<(string? Slug, string? InternalId)> candidates = [];
            if (Json(value) is JsonElement json)
            {
                CollectCandidates(json, candidates);
            }

            if (keySlug is not null || keyInternalId is not null)
            {
                candidates.Insert(0, (keySlug, keyInternalId));
            }

            foreach ((string? slug, string? internalId) candidate in candidates)
            {
                if (candidate.slug is not null && candidate.internalId is not null)
                {
                    return ($"org/{candidate.slug}", candidate.internalId);
                }

                best ??= candidate;
            }
        }

        if (best is { } fallback)
        {
            if (fallback.Slug is string slug)
            {
                return ($"org/{slug}", fallback.InternalId);
            }

            if (fallback.InternalId is string internalId)
            {
                return ($"organizations/{internalId}", internalId);
            }
        }

        return firstInternalId is null ? (null, null) : ($"organizations/{firstInternalId}", firstInternalId);
    }

    private static List<OrganizationCandidate> AllCandidates(
        Dictionary<string, string> storage,
        string? organization,
        string? internalId)
    {
        List<OrganizationCandidate> all = [];
        void Add(string? slug, string? id)
        {
            if ((slug is null && id is null) || all.Any(existing => existing.Slug == slug && existing.InternalId == id))
            {
                return;
            }

            all.Add(new OrganizationCandidate(slug, id));
        }

        Add(organization?.StartsWith("org/", StringComparison.Ordinal) == true ? organization[4..] : null, internalId);
        foreach ((string key, string value) in storage.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            int index = key.IndexOf(ExternalOrgPrefix, StringComparison.Ordinal);
            if (index >= 0)
            {
                string slug = key[(index + ExternalOrgPrefix.Length)..];
                Add(slug is "" or "null" ? null : slug, CleanedOrgId(value));
                continue;
            }

            List<(string? Slug, string? InternalId)> found = [];
            int nameIndex = key.IndexOf("-org_name-", StringComparison.Ordinal);
            Match keyId = OrgIdPattern().Match(key);
            string? keySlug = nameIndex >= 0 ? CleanedSlug(key[(nameIndex + "-org_name-".Length)..]) : null;
            string? keyInternalId = keyId.Success ? CleanedOrgId(keyId.Value) : null;
            if (keySlug is not null || keyInternalId is not null)
            {
                found.Add((keySlug, keyInternalId));
            }

            if (Json(value) is JsonElement json)
            {
                CollectCandidates(json, found);
            }

            foreach ((string? slug, string? id) in found)
            {
                Add(slug, id);
            }
        }

        // A slug-only or ID-only entry adds nothing when a complete pair already
        // names the same organization.
        List<OrganizationCandidate> snapshot = [.. all];
        all.RemoveAll(candidate =>
            (candidate.InternalId is null && snapshot.Any(other => other.InternalId is not null && other.Slug == candidate.Slug)) ||
            (candidate.Slug is null && snapshot.Any(other => other.Slug is not null && other.InternalId == candidate.InternalId)));

        // Complete pairs first, then slugs (the slug path needs no ID), then bare IDs.
        return all
            .OrderBy(candidate => candidate.Slug is not null && candidate.InternalId is not null ? 0 : candidate.Slug is not null ? 1 : 2)
            .Take(8)
            .ToList();
    }

    private static void CollectCandidates(JsonElement element, List<(string? Slug, string? InternalId)> candidates)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            string? slug = null;
            string? internalId = null;
            foreach (string name in new[] { "orgName", "org_name", "externalOrgId", "external_org_id" })
            {
                if (slug is null && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
                {
                    slug = CleanedSlug(value.GetString());
                }
            }

            foreach (string name in new[] { "internalOrgId", "internal_org_id", "org_id", "orgId" })
            {
                if (internalId is null && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
                {
                    internalId = CleanedOrgId(value.GetString());
                }
            }

            if (slug is not null || internalId is not null)
            {
                candidates.Add((slug, internalId));
            }

            foreach (JsonProperty property in element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
            {
                CollectCandidates(property.Value, candidates);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                CollectCandidates(item, candidates);
            }
        }
    }

    private static string? CleanedOrgId(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        string value = Decoded(raw);
        return value.StartsWith("org-", StringComparison.Ordinal) || value.StartsWith("org_", StringComparison.Ordinal)
            ? value
            : null;
    }

    private static string? CleanedSlug(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        string value = Decoded(raw).Trim('/').Trim();
        if (value.Length == 0 || value == "null" || value.StartsWith("org-", StringComparison.Ordinal) ||
            value.StartsWith("org_", StringComparison.Ordinal))
        {
            return null;
        }

        return value.StartsWith("org/", StringComparison.Ordinal) ? value[4..] : value;
    }

    // localStorage values are sometimes JSON-encoded strings ("\"org_x\"").
    private static string Decoded(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"')
        {
            try
            {
                return (JsonSerializer.Deserialize<string>(trimmed) ?? trimmed).Trim();
            }
            catch (JsonException)
            {
            }
        }

        return trimmed.Trim('"').Trim();
    }

    private static JsonElement? Json(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '['))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(trimmed);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex("org[-_][A-Za-z0-9]{8,}")]
    private static partial Regex OrgIdPattern();
}
