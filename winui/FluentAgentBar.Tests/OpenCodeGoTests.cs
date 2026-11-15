using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FluentAgentBar.Tests;

public sealed class OpenCodeGoTests
{
    private const string UsageJson = """
        {"usage":{
          "rolling":{"status":"ok","percent":4,"resetsAt":"2026-11-15T19:06:43.000Z"},
          "weekly":{"status":"ok","percent":73,"resetsAt":"2026-11-16T00:00:00.000Z"},
          "monthly":{"status":"ok","percent":56,"resetsAt":"2026-11-25T12:17:55.000Z"}}}
        """;

    private const string PriceListJson = """
        {"object":"list","data":[
          {"id":"deepseek-v4.1-flash","cost":{
            "text":{"input":{"price":0.15,"cache":{"read":0.003}},"output":{"price":0.6}},
            "multipliers":[{"when":{"utc_days":{"in":["mon","tue","wed","thu","fri"]},"any":[
              {"all":[{"utc_hours":{"gte":"01:00"}},{"utc_hours":{"lt":"04:00"}}]},
              {"all":[{"utc_hours":{"gte":"06:00"}},{"utc_hours":{"lt":"10:00"}}]}]},"factor":2}]}},
          {"id":"grok-4.7","cost":{"text":{
            "input":{"price":2,"cache":{"read":0.5},"overrides":[{"when":{"context":{"gt":200000}},"price":4,"cache":{"read":1}}]},
            "output":{"price":6,"overrides":[{"when":{"context":{"gt":200000}},"price":12}]}}}},
          {"id":"gpt-6-luna","cost":{"text":{
            "input":{"price":0.1,"cache":{"read":0.01,"write":{"30m":0.125,"12h":0.25}}},
            "output":{"price":0.5}}}},
          {"id":"glm-5.3-flash","cost":{"text":{"input":{"price":0.15,"cache":{"read":0.03}},"output":{"price":0.5}}}}
        ]}
        """;

    [Fact]
    public void ParseUsage_MapsTheThreeMetersToRemainingPercent()
    {
        ProviderUsageSnapshot snapshot = OpenCodeGoUsageService.ParseUsage(UsageJson);

        Assert.Equal("Go", snapshot.Plan);
        ProviderQuotaGroup group = Assert.Single(snapshot.Groups);
        Assert.Collection(
            group.Windows,
            window =>
            {
                Assert.Equal("5h", window.Label);
                Assert.Equal(96, window.RemainingPercent);
                Assert.Equal(new DateTimeOffset(2026, 11, 15, 19, 6, 43, TimeSpan.Zero), window.ResetAt);
            },
            window =>
            {
                Assert.Equal("Weekly", window.Label);
                Assert.Equal(27, window.RemainingPercent);
            },
            window =>
            {
                Assert.Equal("Monthly", window.Label);
                Assert.Equal(44, window.RemainingPercent);
            });
    }

    [Fact]
    public void SpendNote_ConvertsWeeklyAndMonthlyPercentToDollarAllowance()
    {
        Assert.Equal(
            "All devices \u2248 $37.50 / $50 this week \u00B7 $57.00 / $100 this month",
            OpenCodeGoUsageService.SpendNote(75, 57, 100));
        Assert.Equal("All devices \u2248 $33.60 / $60 this month", OpenCodeGoUsageService.SpendNote(null, 56, 60));
        Assert.Null(OpenCodeGoUsageService.SpendNote(null, null, 60));
    }

    [Theory]
    [InlineData("deepseek-v4.1-flash", 100)]
    [InlineData("deepseek-v4-pro", 15)]
    [InlineData("glm-5.3-flash", 60)]
    [InlineData("glm-5.3", 15)]
    [InlineData("kimi-k3.1-pro", 15)]
    [InlineData("qwen3.8-flash", 30)]
    [InlineData("some-new-model", 60)]
    public void MonthlyAllowanceFor_UsesLongestGoModelPrefix(string model, double expected)
    {
        Assert.Equal(expected, OpenCodeGoUsageService.MonthlyAllowanceFor(model));
    }

    [Fact]
    public void WithGoSpendNotes_ReadsUsedPercentFromTheWindows()
    {
        ProfileUsage profile = UsageService.MapExternalSnapshot(
            new ProfileConfig { Provider = "opencodego", Label = "Main", Home = "x" },
            OpenCodeGoUsageService.ParseUsage(UsageJson),
            default);

        ProfileUsage noted = UsageService.WithGoSpendNotes(profile, 100);

        Assert.Equal(
            "All devices \u2248 $36.50 / $50 this week \u00B7 $56.00 / $100 this month",
            Assert.Single(noted.QuotaGroups!).Note);
    }

    [Fact]
    public async Task FetchAsync_WithoutSavedKey_ThrowsLoginRequiredWithoutHttp()
    {
        using OpenCodeGoUsageService service = new(
            CreateHttpClient(_ => throw new InvalidOperationException("no HTTP expected")),
            _ => null);

        await Assert.ThrowsAsync<ProviderLoginRequiredException>(
            () => service.FetchAsync("C:\\profiles\\go", CancellationToken.None));
    }

    [Fact]
    public async Task FetchAsync_SendsTheKeyAsBearerAndParsesTheResponse()
    {
        using OpenCodeGoUsageService service = new(
            CreateHttpClient(request =>
            {
                Assert.Equal(OpenCodeGoUsageService.UsageUrl, request.RequestUri?.AbsoluteUri);
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Equal("oc_sk_test", request.Headers.Authorization?.Parameter);
                return JsonResponse(UsageJson);
            }),
            _ => "oc_sk_test");

        ProviderUsageSnapshot snapshot = await service.FetchAsync("C:\\profiles\\go", CancellationToken.None);

        Assert.Equal(3, snapshot.Groups[0].Windows.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task FetchWithKeyAsync_RejectedKey_ThrowsLoginRequired(HttpStatusCode status)
    {
        using OpenCodeGoUsageService service = new(
            CreateHttpClient(_ => JsonResponse("""{"type":"error","error":{"type":"AuthError"}}""", status)),
            _ => null);

        await Assert.ThrowsAsync<ProviderLoginRequiredException>(
            () => service.FetchWithKeyAsync("bad", CancellationToken.None));
    }

    [Fact]
    public void CredentialTarget_IsStablePerProfileFolder()
    {
        Assert.Equal(
            OpenCodeGoUsageService.CredentialTargetFor("C:\\Profiles\\Go\\"),
            OpenCodeGoUsageService.CredentialTargetFor("c:\\profiles\\go"));
        Assert.NotEqual(
            OpenCodeGoUsageService.CredentialTargetFor("C:\\profiles\\go"),
            OpenCodeGoUsageService.CredentialTargetFor("C:\\profiles\\go-2"));
    }

    [Fact]
    public void Price_AppliesThePeakHourMultiplierOnWeekdaysOnly()
    {
        using OpenCodeGoTokenStatsService service = CreateStatsService();

        // Monday 07:00 UTC is inside the 06:00-10:00 peak window.
        OpenCodeGoTokenStatsService.GoTurn peak = Turn("deepseek-v4.1-flash", Utc(2026, 11, 16, 7), 1_000_000, 1_000_000);
        // Saturday at the same hour is off-peak.
        OpenCodeGoTokenStatsService.GoTurn weekend = peak with { CreatedMs = Utc(2026, 11, 14, 7) };
        // Monday 05:00 UTC falls between the two windows.
        OpenCodeGoTokenStatsService.GoTurn gap = peak with { CreatedMs = Utc(2026, 11, 16, 5) };

        Assert.Equal(1.50, service.Price(peak).CostUsd, 6);
        Assert.Equal(0.75, service.Price(weekend).CostUsd, 6);
        Assert.Equal(0.75, service.Price(gap).CostUsd, 6);
    }

    [Fact]
    public void Price_UsesLongContextOverridesAndBillsReasoningAsOutput()
    {
        using OpenCodeGoTokenStatsService service = CreateStatsService();
        long saturday = Utc(2026, 11, 14, 12);

        TokenStats small = service.Price(Turn("grok-4.7", saturday, 100_000, 0, reasoning: 1_000_000));
        Assert.Equal(1_000_000, small.OutputTokens);
        Assert.Equal((100_000 * 2.0 + 1_000_000 * 6.0) / 1_000_000, small.CostUsd, 6);

        TokenStats large = service.Price(Turn("grok-4.7", saturday, 100_000, 1_000_000, cacheRead: 200_000));
        Assert.Equal((100_000 * 4.0 + 1_000_000 * 12.0 + 200_000 * 1.0) / 1_000_000, large.CostUsd, 6);
    }

    [Fact]
    public void Price_ReadsRetentionMapCacheWriteAndFlagsUnknownModels()
    {
        using OpenCodeGoTokenStatsService service = CreateStatsService();
        long saturday = Utc(2026, 11, 14, 12);

        TokenStats luna = service.Price(Turn("gpt-6-luna", saturday, 0, 0, cacheWrite: 1_000_000));
        Assert.Equal(0.125, luna.CostUsd, 6);

        TokenStats unknown = service.Price(Turn("mystery-model-9", saturday, 10, 5));
        Assert.Equal(0, unknown.CostUsd);
        Assert.Equal(15, unknown.UnpricedTokens);
    }

    [Fact]
    public void Compute_ReadsOnlyGoTurnsFromBothStoresAndDedupes()
    {
        string directory = Path.Combine(Path.GetTempPath(), "FluentAgentBar.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string databasePath = Path.Combine(directory, "opencode.db");
        try
        {
            DateTime today = new(2026, 11, 14);
            long todayMs = new DateTimeOffset(today.AddHours(12)).ToUnixTimeMilliseconds();
            long yesterdayMs = new DateTimeOffset(today.AddDays(-1).AddHours(12)).ToUnixTimeMilliseconds();
            long oldMs = new DateTimeOffset(today.AddDays(-30)).ToUnixTimeMilliseconds();
            long mixMs = new DateTimeOffset(today.AddDays(-20).AddHours(12)).ToUnixTimeMilliseconds();

            using (SqliteConnection connection = new($"Data Source={databasePath};Pooling=False"))
            {
                connection.Open();
                Execute(connection, """
                    CREATE TABLE session_message (id text PRIMARY KEY, session_id text, type text, seq integer,
                        time_created integer, time_updated integer, data text);
                    CREATE TABLE message (id text PRIMARY KEY, session_id text,
                        time_created integer, time_updated integer, data text);
                    """);
                InsertV2(connection, "m1", "assistant", todayMs, "opencode-go", "glm-5.3-flash", 1000, 500, 100, 2000);
                InsertV2(connection, "m2", "assistant", todayMs, "openrouter", "glm-5.3-flash", 9999, 9999, 0, 0);
                InsertV2(connection, "m3", "user", todayMs, "opencode-go", "glm-5.3-flash", 9999, 9999, 0, 0);
                InsertV2(connection, "m4", "assistant", yesterdayMs, "opencode-go", "glm-5.3-flash", 10, 20, 0, 0);
                InsertV2(connection, "m5", "assistant", oldMs, "opencode-go", "glm-5.3-flash", 9999, 9999, 0, 0);
                // Outside the chart but inside the allowance mix (a Sunday: no peak multiplier).
                InsertV2(connection, "m6", "assistant", mixMs, "opencode-go", "deepseek-v4.1-flash", 1_000_000, 0, 0, 0);
                // v1 row duplicating m1 plus one v1-only turn.
                InsertV1(connection, "m1", todayMs, "opencode-go", "glm-5.3-flash", 1000, 500);
                InsertV1(connection, "v1", todayMs, "opencode-go", "glm-5.3-flash", 1, 2);
            }

            using OpenCodeGoTokenStatsService service = CreateStatsService(() => databasePath);
            TokenReport? report = service.Compute(databasePath, today);

            Assert.NotNull(report);
            TokenStats todayStats = report!.Today!;
            Assert.Equal(1001, todayStats.InputTokens);
            Assert.Equal(500 + 100 + 2, todayStats.OutputTokens);
            Assert.Equal(2000, todayStats.CacheReadTokens);
            Assert.Equal((1001 * 0.15 + 602 * 0.5 + 2000 * 0.03) / 1_000_000, todayStats.CostUsd, 9);
            Assert.Equal(7, report.Daily.Count);
            Assert.Equal(30, report.Daily[^2].Stats.InputTokens + report.Daily[^2].Stats.OutputTokens);

            double glmCost = todayStats.CostUsd + report.Daily[^2].Stats.CostUsd;
            double deepSeekCost = 0.15;
            Assert.Equal(
                (glmCost + deepSeekCost) / ((glmCost / 60) + (deepSeekCost / 100)),
                report.QuotaAllowanceUsd!.Value,
                6);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static OpenCodeGoTokenStatsService CreateStatsService(Func<string?>? databasePath = null)
    {
        OpenCodeGoTokenStatsService service = new(ModelPricingCatalog.BuiltIn, null, databasePath ?? (() => null));
        service.SetPriceListForTests(PriceListJson);
        return service;
    }

    private static OpenCodeGoTokenStatsService.GoTurn Turn(
        string model,
        long createdMs,
        long input,
        long output,
        long reasoning = 0,
        long cacheRead = 0,
        long cacheWrite = 0)
    {
        return new OpenCodeGoTokenStatsService.GoTurn("id", createdMs, model, input, output, reasoning, cacheRead, cacheWrite);
    }

    private static long Utc(int year, int month, int day, int hour)
    {
        return new DateTimeOffset(year, month, day, hour, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void InsertV2(
        SqliteConnection connection,
        string id,
        string type,
        long createdMs,
        string provider,
        string model,
        long input,
        long output,
        long reasoning,
        long cacheRead)
    {
        string data = $$$"""
            {"model":{"id":"{{{model}}}","providerID":"{{{provider}}}"},
             "tokens":{"input":{{{input}}},"output":{{{output}}},"reasoning":{{{reasoning}}},"cache":{"read":{{{cacheRead}}},"write":0 } } }
            """;
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "INSERT INTO session_message VALUES ($id, 's', $type, 0, $time, $time, $data)";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$time", createdMs);
        command.Parameters.AddWithValue("$data", data);
        command.ExecuteNonQuery();
    }

    private static void InsertV1(
        SqliteConnection connection,
        string id,
        long createdMs,
        string provider,
        string model,
        long input,
        long output)
    {
        string data = $$$"""
            {"role":"assistant","providerID":"{{{provider}}}","modelID":"{{{model}}}",
             "tokens":{"input":{{{input}}},"output":{{{output}}},"reasoning":0,"cache":{"read":0,"write":0 } } }
            """;
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "INSERT INTO message VALUES ($id, 's', $time, $time, $data)";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$time", createdMs);
        command.Parameters.AddWithValue("$data", data);
        command.ExecuteNonQuery();
    }

    private static HttpClient CreateHttpClient(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        return new HttpClient(new DelegateHandler(respond));
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(respond(request));
        }
    }
}
