using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FluentAgentBar;

// Seven-day token history and cost for OpenCode Go, read from opencode's local
// SQLite store (%USERPROFILE%\.local\share\opencode\opencode.db, or
// $XDG_DATA_HOME\opencode). Assistant turns live in session_message (v2) and,
// for older installs, in message (v1); only provider "opencode-go" counts.
//
// opencode records cost 0 for subscription turns, so the cost is recomputed
// from the Go price list (https://opencode.ai/zen/go/v1/models, USD per
// million tokens), including its long-context overrides and peak-hour
// multipliers. Models missing from that list fall back to the shared catalog.
internal sealed class OpenCodeGoTokenStatsService : IDisposable
{
    internal const string ProviderId = "opencode-go";
    internal const string ModelsUrl = "https://opencode.ai/zen/go/v1/models";
    // How far back the model mix behind the Go dollar allowance is weighed.
    internal const int AllowanceMixDays = 30;

    private static readonly TimeSpan PriceRefreshInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan PriceRetryDelay = TimeSpan.FromHours(1);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly ModelPricingCatalog _fallbackPricing;
    private readonly HttpClient? _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<string?> _databasePath;
    private IReadOnlyDictionary<string, GoModelPrice> _prices = new Dictionary<string, GoModelPrice>();
    private DateTimeOffset _nextPriceRefresh = DateTimeOffset.MinValue;

    public OpenCodeGoTokenStatsService(ModelPricingCatalog fallbackPricing)
        : this(fallbackPricing, new HttpClient(), DefaultDatabasePath, ownsHttpClient: true)
    {
    }

    // Test seam: a null HttpClient keeps the price list empty (fallback only).
    internal OpenCodeGoTokenStatsService(
        ModelPricingCatalog fallbackPricing,
        HttpClient? httpClient,
        Func<string?> databasePath)
        : this(fallbackPricing, httpClient, databasePath, ownsHttpClient: false)
    {
    }

    private OpenCodeGoTokenStatsService(
        ModelPricingCatalog fallbackPricing,
        HttpClient? httpClient,
        Func<string?> databasePath,
        bool ownsHttpClient)
    {
        _fallbackPricing = fallbackPricing;
        _httpClient = httpClient;
        _databasePath = databasePath;
        _ownsHttpClient = ownsHttpClient;
    }

    internal static string? DefaultDatabasePath()
    {
        string? dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(dataHome))
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(userProfile))
            {
                return null;
            }

            dataHome = Path.Combine(userProfile, ".local", "share");
        }

        return Path.Combine(dataHome, "opencode", "opencode.db");
    }

    public async Task<TokenReport?> ComputeAsync(DateTime? today = null)
    {
        string? databasePath = _databasePath();
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
        {
            return null;
        }

        await RefreshPricesAsync();
        DateTime reportToday = (today ?? DateTime.Today).Date;
        return await Task.Run(() => Compute(databasePath, reportToday));
    }

    internal TokenReport? Compute(string databasePath, DateTime today)
    {
        DateTime minDay = today.AddDays(-(TokenStatsService.HistoryDays - 1));
        // The model mix behind the quota allowance looks back further than the
        // chart: a quiet week would otherwise leave nothing to weigh.
        DateTime mixMinDay = today.AddDays(-(AllowanceMixDays - 1));
        long minMs = new DateTimeOffset(mixMinDay).ToUnixTimeMilliseconds();
        Dictionary<DateTime, TokenStatsService.TokenAccumulator> buckets = [];
        double mixCost = 0;
        double mixAllowanceShare = 0;

        try
        {
            SqliteConnectionStringBuilder builder = new()
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            };
            using SqliteConnection connection = new(builder.ToString());
            connection.Open();

            HashSet<string> seen = new(StringComparer.Ordinal);
            foreach (GoTurn turn in ReadTurns(connection, minMs))
            {
                if (!seen.Add(turn.Id))
                {
                    continue;
                }

                DateTime day = DateTimeOffset.FromUnixTimeMilliseconds(turn.CreatedMs).LocalDateTime.Date;
                if (day < mixMinDay || day > today)
                {
                    continue;
                }

                TokenStats priced = Price(turn);
                mixCost += priced.CostUsd;
                mixAllowanceShare += priced.CostUsd / OpenCodeGoUsageService.MonthlyAllowanceFor(turn.Model);
                if (day >= minDay)
                {
                    TokenStatsService.AddToBucket(buckets, day, priced);
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"OpenCode history read failed: {ex.GetType().Name}");
            return null;
        }

        // Dollars over allowance-weighted dollars: the allowance one percent
        // stands for, assuming other devices use the same model mix.
        double? allowance = mixAllowanceShare > 0 ? mixCost / mixAllowanceShare : null;
        TokenReport? report = TokenStatsService.ToReport(buckets, minDay, today);
        if (report is null && allowance is null)
        {
            return null;
        }

        return (report ?? new TokenReport(null, [])) with { QuotaAllowanceUsd = allowance };
    }

    private static IEnumerable<GoTurn> ReadTurns(SqliteConnection connection, long minMs)
    {
        // v2 store (current opencode).
        foreach (GoTurn turn in Query(connection, minMs, """
            SELECT id, time_created,
                   json_extract(data, '$.model.id'),
                   json_extract(data, '$.tokens.input'),
                   json_extract(data, '$.tokens.output'),
                   json_extract(data, '$.tokens.reasoning'),
                   json_extract(data, '$.tokens.cache.read'),
                   json_extract(data, '$.tokens.cache.write')
            FROM session_message
            WHERE type = 'assistant' AND time_created >= $min
              AND json_extract(data, '$.model.providerID') = $provider
            """))
        {
            yield return turn;
        }

        // v1 store (older installs; absent once migrated away).
        foreach (GoTurn turn in Query(connection, minMs, """
            SELECT id, time_created,
                   json_extract(data, '$.modelID'),
                   json_extract(data, '$.tokens.input'),
                   json_extract(data, '$.tokens.output'),
                   json_extract(data, '$.tokens.reasoning'),
                   json_extract(data, '$.tokens.cache.read'),
                   json_extract(data, '$.tokens.cache.write')
            FROM message
            WHERE time_created >= $min
              AND json_extract(data, '$.role') = 'assistant'
              AND json_extract(data, '$.providerID') = $provider
            """))
        {
            yield return turn;
        }
    }

    private static List<GoTurn> Query(SqliteConnection connection, long minMs, string sql)
    {
        List<GoTurn> turns = [];
        try
        {
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$min", minMs);
            command.Parameters.AddWithValue("$provider", ProviderId);
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                turns.Add(new GoTurn(
                    reader.GetString(0),
                    reader.GetInt64(1),
                    reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                    ReadLong(reader, 3),
                    ReadLong(reader, 4),
                    ReadLong(reader, 5),
                    ReadLong(reader, 6),
                    ReadLong(reader, 7)));
            }
        }
        catch (SqliteException ex) when (ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
        {
        }

        return turns;
    }

    private static long ReadLong(SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? 0 : Math.Max(0, Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture));
    }

    // Reasoning is billed at the output rate, as opencode itself does.
    internal TokenStats Price(GoTurn turn)
    {
        TokenStats usage = new(
            turn.Input,
            turn.Output + turn.Reasoning,
            turn.CacheRead,
            turn.CacheWrite);

        if (_prices.TryGetValue(turn.Model, out GoModelPrice? price))
        {
            return usage with { CostUsd = price.Cost(turn), UnpricedTokens = 0 };
        }

        if (_fallbackPricing.TryGetPricing(turn.Model, out ModelPricing? fallback))
        {
            ModelPricing pricing = fallback!;
            double cost = ((usage.InputTokens * pricing.Input) +
                    (usage.OutputTokens * pricing.Output) +
                    (usage.CacheReadTokens * pricing.CacheRead) +
                    (usage.CacheCreationTokens * pricing.CacheWrite)) / 1_000_000.0;
            return usage with { CostUsd = cost, UnpricedTokens = 0 };
        }

        return usage with { CostUsd = 0, UnpricedTokens = usage.TotalInputTokens + usage.OutputTokens };
    }

    private async Task RefreshPricesAsync()
    {
        if (_httpClient is null || DateTimeOffset.UtcNow < _nextPriceRefresh)
        {
            return;
        }

        try
        {
            using CancellationTokenSource timeout = new(RequestTimeout);
            string json = await _httpClient.GetStringAsync(ModelsUrl, timeout.Token);
            Dictionary<string, GoModelPrice> prices = ParsePriceList(json);
            if (prices.Count > 0)
            {
                _prices = prices;
            }

            _nextPriceRefresh = DateTimeOffset.UtcNow + PriceRefreshInterval;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Debug.WriteLine($"OpenCode Go price list fetch failed: {ex.GetType().Name}");
            _nextPriceRefresh = DateTimeOffset.UtcNow + PriceRetryDelay;
        }
    }

    internal void SetPriceListForTests(string json)
    {
        _prices = ParsePriceList(json);
    }

    // {"data":[{"id":"glm-5.3-flash","cost":{"text":{"input":{"price":0.15,"cache":{"read":0.03}},
    //   "output":{"price":0.5}},"multipliers":[{"when":{...},"factor":2}]}}]}
    internal static Dictionary<string, GoModelPrice> ParsePriceList(string json)
    {
        Dictionary<string, GoModelPrice> prices = new(StringComparer.Ordinal);
        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out JsonElement data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            return prices;
        }

        foreach (JsonElement model in data.EnumerateArray())
        {
            if (!model.TryGetProperty("id", out JsonElement id) ||
                id.ValueKind != JsonValueKind.String ||
                !model.TryGetProperty("cost", out JsonElement cost) ||
                !cost.TryGetProperty("text", out JsonElement text) ||
                !text.TryGetProperty("input", out JsonElement input) ||
                !text.TryGetProperty("output", out JsonElement output) ||
                ReadPrice(input) is not double inputPrice ||
                ReadPrice(output) is not double outputPrice)
            {
                continue;
            }

            List<GoPriceOverride> overrides = [];
            AddOverrides(input, overrides, isInput: true);
            AddOverrides(output, overrides, isInput: false);

            List<GoMultiplier> multipliers = [];
            if (cost.TryGetProperty("multipliers", out JsonElement multiplierArray) &&
                multiplierArray.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement multiplier in multiplierArray.EnumerateArray())
                {
                    if (multiplier.TryGetProperty("when", out JsonElement when) &&
                        multiplier.TryGetProperty("factor", out JsonElement factor) &&
                        factor.ValueKind == JsonValueKind.Number)
                    {
                        multipliers.Add(new GoMultiplier(when.Clone(), factor.GetDouble()));
                    }
                }
            }

            prices[id.GetString()!] = new GoModelPrice(
                new GoRates(inputPrice, outputPrice, ReadCache(input, "read"), ReadCache(input, "write")),
                overrides,
                multipliers);
        }

        return prices;
    }

    private static void AddOverrides(JsonElement side, List<GoPriceOverride> overrides, bool isInput)
    {
        if (!side.TryGetProperty("overrides", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement entry in array.EnumerateArray())
        {
            if (entry.TryGetProperty("when", out JsonElement when) && ReadPrice(entry) is double price)
            {
                overrides.Add(new GoPriceOverride(
                    when.Clone(),
                    isInput,
                    price,
                    isInput ? ReadCache(entry, "read") : null,
                    isInput ? ReadCache(entry, "write") : null));
            }
        }
    }

    private static double? ReadPrice(JsonElement element)
    {
        return element.TryGetProperty("price", out JsonElement price) && price.ValueKind == JsonValueKind.Number
            ? price.GetDouble()
            : null;
    }

    // Cache write is either a number or a per-retention map ({"30m":..,"12h":..});
    // the shortest retention is opencode's default.
    private static double? ReadCache(JsonElement element, string kind)
    {
        if (!element.TryGetProperty("cache", out JsonElement cache) ||
            !cache.TryGetProperty(kind, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.GetDouble();
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Number)
                {
                    return property.Value.GetDouble();
                }
            }
        }

        return null;
    }

    // Conditions seen in the Go price list: utc_days, utc_hours, date and
    // context, combined with any/all. Unknown conditions never match, so an
    // unfamiliar rule leaves the base price instead of guessing.
    internal static bool Matches(JsonElement when, DateTimeOffset utc, long contextTokens)
    {
        if (when.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty condition in when.EnumerateObject())
        {
            bool matched = condition.Name switch
            {
                "any" => condition.Value.ValueKind == JsonValueKind.Array &&
                    condition.Value.EnumerateArray().Any(item => Matches(item, utc, contextTokens)),
                "all" => condition.Value.ValueKind == JsonValueKind.Array &&
                    condition.Value.EnumerateArray().All(item => Matches(item, utc, contextTokens)),
                "utc_days" => MatchesDay(condition.Value, utc),
                "utc_hours" => MatchesRange(condition.Value, utc.ToString("HH:mm", CultureInfo.InvariantCulture)),
                "date" => MatchesRange(condition.Value, utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                "context" => MatchesNumber(condition.Value, contextTokens),
                _ => false
            };
            if (!matched)
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesDay(JsonElement rule, DateTimeOffset utc)
    {
        string day = utc.DayOfWeek.ToString()[..3].ToLowerInvariant();
        return rule.TryGetProperty("in", out JsonElement days) &&
            days.ValueKind == JsonValueKind.Array &&
            days.EnumerateArray().Any(item =>
                item.ValueKind == JsonValueKind.String &&
                string.Equals(item.GetString(), day, StringComparison.OrdinalIgnoreCase));
    }

    // "HH:mm" and "yyyy-MM-dd" compare correctly as ordinal strings.
    private static bool MatchesRange(JsonElement rule, string value)
    {
        if (rule.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty bound in rule.EnumerateObject())
        {
            if (bound.Value.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            int comparison = string.CompareOrdinal(value, bound.Value.GetString());
            bool ok = bound.Name switch
            {
                "gte" => comparison >= 0,
                "gt" => comparison > 0,
                "lt" => comparison < 0,
                "lte" => comparison <= 0,
                _ => false
            };
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesNumber(JsonElement rule, long value)
    {
        if (rule.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty bound in rule.EnumerateObject())
        {
            if (bound.Value.ValueKind != JsonValueKind.Number)
            {
                return false;
            }

            double limit = bound.Value.GetDouble();
            bool ok = bound.Name switch
            {
                "gt" => value > limit,
                "gte" => value >= limit,
                "lt" => value < limit,
                "lte" => value <= limit,
                _ => false
            };
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient?.Dispose();
        }
    }

    internal sealed record GoTurn(
        string Id,
        long CreatedMs,
        string Model,
        long Input,
        long Output,
        long Reasoning,
        long CacheRead,
        long CacheWrite);

    internal sealed record GoRates(double Input, double Output, double? CacheRead, double? CacheWrite);

    internal sealed record GoPriceOverride(
        JsonElement When,
        bool IsInput,
        double Price,
        double? CacheRead,
        double? CacheWrite);

    internal sealed record GoMultiplier(JsonElement When, double Factor);

    internal sealed record GoModelPrice(
        GoRates Rates,
        IReadOnlyList<GoPriceOverride> Overrides,
        IReadOnlyList<GoMultiplier> Multipliers)
    {
        public double Cost(GoTurn turn)
        {
            DateTimeOffset utc = DateTimeOffset.FromUnixTimeMilliseconds(turn.CreatedMs);
            long context = turn.Input + turn.CacheRead + turn.CacheWrite;

            double input = Rates.Input;
            double output = Rates.Output;
            double cacheRead = Rates.CacheRead ?? 0;
            double cacheWrite = Rates.CacheWrite ?? 0;
            foreach (GoPriceOverride entry in Overrides)
            {
                if (!Matches(entry.When, utc, context))
                {
                    continue;
                }

                if (entry.IsInput)
                {
                    input = entry.Price;
                    cacheRead = entry.CacheRead ?? cacheRead;
                    cacheWrite = entry.CacheWrite ?? cacheWrite;
                }
                else
                {
                    output = entry.Price;
                }
            }

            double factor = 1;
            foreach (GoMultiplier multiplier in Multipliers)
            {
                if (Matches(multiplier.When, utc, context))
                {
                    factor *= multiplier.Factor;
                }
            }

            double cost = (turn.Input * input) +
                ((turn.Output + turn.Reasoning) * output) +
                (turn.CacheRead * cacheRead) +
                (turn.CacheWrite * cacheWrite);
            return cost * factor / 1_000_000.0;
        }
    }
}
