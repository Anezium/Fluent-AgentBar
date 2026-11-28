using Xunit;
using System.Net;
using System.Text;

namespace FluentAgentBar.Tests;

public sealed class PluginRuntimeTests
{
    private const string TavilyFixture =
        """{"key":{"usage":150,"limit":200},"account":{"current_plan":"Bootstrap","plan_usage":500,"plan_limit":1000,"paygo_usage":25,"paygo_limit":100}}""";

    [Fact]
    public void EveryBundledPluginLoadsItsDefinition()
    {
        Assert.True(PluginCatalog.Entries.Count >= 70, $"only {PluginCatalog.Entries.Count} plugins bundled");
        List<string> failures = [];
        foreach (PluginCatalogEntry entry in PluginCatalog.Entries)
        {
            try
            {
                PluginDefinition definition = PluginCatalog.DefinitionFor(entry);
                if (definition.Id != entry.Id)
                {
                    failures.Add($"{entry.Id}: script declares '{definition.Id}'");
                }

                if (definition.Endpoints.Count == 0)
                {
                    failures.Add($"{entry.Id}: no endpoints");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{entry.Id}: {ex.GetType().Name} {ex.Message}");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void PluginProvidersAreRegisteredWithTheirNames()
    {
        Assert.Equal("plugin.tavily", AppConfigStore.NormalizeProvider("plugin.tavily"));
        Assert.Equal("plugin.tavily", AppConfigStore.NormalizeProvider("Tavily"));
        Assert.Equal("Tavily", AppConfigStore.DisplayNameFor("plugin.tavily"));
        Assert.True(AppConfigStore.IsPluginProvider("plugin.openrouter"));
        Assert.False(AppConfigStore.IsPluginProvider("codex"));
        Assert.Equal("codex", AppConfigStore.NormalizeProvider("not-a-provider"));
        Assert.Contains("plugin.deepinfra", AppConfigStore.AllProviders);
    }

    [Fact]
    public async Task TavilyMapsPlanAndKeyWindowsWithInjectedBearerAuth()
    {
        List<HttpRequestMessage> requests = [];
        using PluginUsageService service = CreateService(request =>
        {
            requests.Add(request);
            return Json(HttpStatusCode.OK, TavilyFixture);
        });

        ProviderUsageSnapshot snapshot = await FetchAsync(service, "tavily", secrets: new() { ["TAVILY_API_KEY"] = "tvly-secret" });

        HttpRequestMessage request = Assert.Single(requests);
        Assert.Equal("https://api.tavily.com/usage", request.RequestUri!.ToString());
        Assert.Equal("Bearer tvly-secret", request.Headers.Authorization!.ToString());
        Assert.Equal("Bootstrap", snapshot.Plan);
        ProviderQuotaGroup group = snapshot.Groups[0];
        Assert.Equal(["Plan credits", "API key"], group.Windows.Select(window => window.Label));
        Assert.Equal([50, 25], group.Windows.Select(window => window.RemainingPercent));
        Assert.Contains(snapshot.Groups, detail => detail.Name == "Account plan" &&
            detail.Rows.Contains(new ProviderDetailRow("Used", "500 credits")));
    }

    [Fact]
    public async Task MissingKeySurfacesAsLoginRequired()
    {
        using PluginUsageService service = CreateService(_ => Json(HttpStatusCode.OK, TavilyFixture));

        ProviderLoginRequiredException error = await Assert.ThrowsAsync<ProviderLoginRequiredException>(
            () => FetchAsync(service, "tavily", secrets: []));
        Assert.Contains("Tavily", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnauthorizedResponseSurfacesAsLoginRequired()
    {
        using PluginUsageService service = CreateService(_ => Json(HttpStatusCode.Unauthorized, "{}"));

        await Assert.ThrowsAsync<ProviderLoginRequiredException>(
            () => FetchAsync(service, "tavily", secrets: new() { ["TAVILY_API_KEY"] = "bad" }));
    }

    [Fact]
    public async Task ServerErrorSurfacesThePluginMessage()
    {
        using PluginUsageService service = CreateService(_ => Json(HttpStatusCode.BadGateway, "{}"));

        ProviderStatusException error = await Assert.ThrowsAsync<ProviderStatusException>(
            () => FetchAsync(service, "tavily", secrets: new() { ["TAVILY_API_KEY"] = "key" }));
        Assert.Contains("HTTP 502", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeepInfraBalanceBecomesANote()
    {
        using PluginUsageService service = CreateService(request => request.RequestUri!.AbsolutePath switch
        {
            "/payment/checklist" => Json(HttpStatusCode.OK, """{"stripe_balance":-99.75,"recent":3.94,"limit":20}"""),
            _ => Json(HttpStatusCode.OK, """{"months":[{"period":"2026-11","total_cost":394}]}""")
        });

        ProviderUsageSnapshot snapshot = await FetchAsync(service, "deepinfra", secrets: new() { ["DEEPINFRA_API_KEY"] = "key" });

        ProviderQuotaGroup group = snapshot.Groups[0];
        Assert.Equal("$95.81 available · $3.94 spent this month · $3.94 of $20.00 · Billing cycle", group.Note);
        // Balance-only providers draw their bar from the spend limit, not the 0/100 status window.
        ProviderQuotaWindow window = Assert.Single(group.Windows);
        Assert.Equal("Billing cycle", window.Label);
        Assert.Equal(80, window.RemainingPercent);
    }

    [Fact]
    public async Task CookiePluginSendsThePastedCookieHeader()
    {
        List<HttpRequestMessage> requests = [];
        using PluginUsageService service = CreateService(request =>
        {
            requests.Add(request);
            return Json(HttpStatusCode.Unauthorized, "{}");
        });

        await Assert.ThrowsAsync<ProviderLoginRequiredException>(() => FetchAsync(
            service,
            "t3chat",
            secrets: new() { [PluginUsageService.CookieHeaderKey] = "Cookie: session=abc123; other=1" }));

        HttpRequestMessage request = Assert.Single(requests);
        Assert.Equal("t3.chat", request.RequestUri!.Host);
        Assert.Equal("session=abc123; other=1", string.Join("; ", request.Headers.GetValues("Cookie")));
    }

    [Fact]
    public async Task CookiePluginWithoutCookieIsLoginRequired()
    {
        using PluginUsageService service = CreateService(_ => Json(HttpStatusCode.OK, "{}"));

        await Assert.ThrowsAsync<ProviderLoginRequiredException>(() => FetchAsync(service, "t3chat", secrets: []));
    }

    [Fact]
    public async Task UndeclaredOriginIsRejectedBeforeAnyRequest()
    {
        const string script = """
            defineProvider({
              id: "probe", name: "Probe", endpoints: ["https://api.example.com"], settings: [],
              async fetchUsage(ctx) {
                try { await ctx.http.get("https://evil.example.net/steal"); }
                catch (error) { return { primary: { usedPercent: 10, title: error.message } }; }
                return { empty: true };
              },
            });
            """;
        int calls = 0;
        using PluginRuntime runtime = new(new HttpClient(new DelegateHandler(_ =>
        {
            calls++;
            return Json(HttpStatusCode.OK, "{}");
        })));

        string json = await runtime.FetchJsonAsync(script, EmptyInputs(), CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.Contains("is not declared", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostSupportsPostJsonDatesAndRetry()
    {
        const string script = """
            defineProvider({
              id: "probe", name: "Probe", endpoints: ["https://api.example.com"],
              auth: { type: "x-api-key", secret: "KEY" },
              settings: [{ key: "KEY", title: "Key", type: "secure" }],
              async fetchUsage(ctx) {
                const first = await ctx.http.get("https://api.example.com/flaky", { retryPolicy: "transientIdempotent" });
                const posted = await ctx.http.postJSON("https://api.example.com/q", { body: { hello: "world" } });
                return {
                  primary: { usedPercent: ctx.pct(posted.json.used, posted.json.limit), resetsAt: ctx.date.unixSeconds(1767225600) },
                  details: [{ title: "Echo", rows: [{ label: "Status", value: String(first.status) },
                    { label: "Money", value: ctx.format.usd(1234.5) }] }],
                };
              },
            });
            """;
        int flaky = 0;
        string? postedBody = null;
        string? apiKey = null;
        using PluginRuntime runtime = new(
            new HttpClient(new DelegateHandler(request =>
            {
                apiKey = request.Headers.GetValues("x-api-key").Single();
                if (request.RequestUri!.AbsolutePath == "/flaky")
                {
                    return ++flaky == 1 ? Json(HttpStatusCode.ServiceUnavailable, "{}") : Json(HttpStatusCode.OK, "{}");
                }

                postedBody = request.Content!.ReadAsStringAsync().Result;
                return Json(HttpStatusCode.OK, """{"used":30,"limit":120}""");
            })),
            delay: (_, _) => Task.CompletedTask);

        string json = await runtime.FetchJsonAsync(script, new PluginInputs(
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["KEY"] = "k-1" },
            null), CancellationToken.None);
        ProviderUsageSnapshot snapshot = PluginSnapshotMapper.Map(json, Entry("probe"));

        Assert.Equal(2, flaky);
        Assert.Equal("k-1", apiKey);
        Assert.Equal("""{"hello":"world"}""", postedBody);
        ProviderQuotaWindow window = snapshot.Groups[0].Windows.Single();
        Assert.Equal(75, window.RemainingPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1767225600), window.ResetAt);
        Assert.Equal(
            [new ProviderDetailRow("Status", "200"), new ProviderDetailRow("Money", "$1,234.50")],
            snapshot.Groups[1].Rows);
    }

    [Theory]
    [InlineData("a=b; c=d", "a=b; c=d")]
    [InlineData("Cookie: a=b", "a=b")]
    [InlineData("curl 'https://x' -H 'accept: */*' -H 'cookie: s=1; t=2' --compressed", "s=1; t=2")]
    public void CookieHeadersAreNormalized(string raw, string expected)
    {
        Assert.Equal(expected, PluginRuntime.NormalizeCookieHeader(raw));
    }

    [Fact]
    public void PluginProvidersGetTheirCodexBarMarkOrTheFallbackRing()
    {
        Assert.Equal(PluginCatalog.Find("tavily")!.Icon!.Data, ProviderIcons.PathDataFor("plugin.tavily"));
        PluginCatalogEntry withoutIcon = PluginCatalog.Entries.First(entry => entry.Icon is null);
        Assert.Equal(ProviderIcons.PluginFallbackPathData, ProviderIcons.PathDataFor(PluginCatalog.ProviderIdFor(withoutIcon)));
        Assert.Equal((0, 0, 55, 55), ProviderIcons.ViewBoxFor("plugin.tavily"));
    }

    [Theory]
    [InlineData("#1B1B1B")]
    [InlineData("#FFFFFF")]
    [InlineData("#FF60FF")]
    [InlineData("#2A3275")]
    public void PluginBrandColoursAreCalmedIntoTheTintBand(string brand)
    {
        Windows.UI.Color color = MockUsageData.CalmTint(Windows.UI.Color.FromArgb(
            255,
            Convert.ToByte(brand[1..3], 16),
            Convert.ToByte(brand[3..5], 16),
            Convert.ToByte(brand[5..7], 16)));
        double lightness = (Math.Max(color.R, Math.Max(color.G, color.B)) + Math.Min(color.R, Math.Min(color.G, color.B))) / 510.0;
        Assert.InRange(lightness, 0.57, 0.73);
    }

    [Fact]
    public void CostUsageBecomesASevenDayHistoryEndingAtWindowEnd()
    {
        const string json = """
            {"primary":{"usedPercent":10},
             "costUsage":{"currency":"EUR","historyDays":2,"windowEnd":"2026-11-20","entries":[
               {"date":"2026-11-18","inputTokens":100,"outputTokens":10,"requests":0,"cost":1.5},
               {"date":"2026-11-18","inputTokens":50,"outputTokens":5,"cachedTokens":7,"requests":0,"cost":0.5,"model":"b"},
               {"date":"2026-11-20","inputTokens":1,"outputTokens":2,"requests":0,"cost":0.25}]}}
            """;

        ProviderUsageSnapshot snapshot = PluginSnapshotMapper.Map(json, Entry("probe"));

        Assert.Equal("€", snapshot.CurrencySymbol);
        Assert.Equal(7, snapshot.Daily.Count);
        Assert.Equal(new DateTime(2026, 11, 14), snapshot.Daily[0].Date);
        Assert.Equal(new DateTime(2026, 11, 20), snapshot.Daily[^1].Date);
        ProviderDailyUsage busy = snapshot.Daily.Single(day => day.Date == new DateTime(2026, 11, 18));
        Assert.Equal((150L, 15L, 7L, 2.0), (busy.InputTokens, busy.OutputTokens, busy.CachedTokens, busy.Cost));
        Assert.Equal(0, snapshot.Daily.Single(day => day.Date == new DateTime(2026, 11, 19)).Cost);
    }

    [Fact]
    public void OpaqueOrganizationIdsAreNotShownAsThePlan()
    {
        ProviderUsageSnapshot idOnly = PluginSnapshotMapper.Map(
            """{"primary":{"usedPercent":1},"identity":{"organization":"org_7340f73a16b4426fa20bd7e3a062a087"}}""",
            Entry("probe"));
        ProviderUsageSnapshot slug = PluginSnapshotMapper.Map(
            """{"primary":{"usedPercent":1},"identity":{"organization":"acme-team"}}""",
            Entry("probe"));

        Assert.Equal(string.Empty, idOnly.Plan);
        Assert.Equal("acme-team", slug.Plan);
    }

    [Theory]
    [InlineData(2026, 11, 28, 22, 30, "22:30")]
    [InlineData(2026, 12, 1, 1, 0, "Tue 1 Dec 01:00")]
    [InlineData(2026, 11, 29, 9, 0, "Sun 29 Nov 09:00")]
    public void ResetTimesShowDayAndMonthUnlessToday(int year, int month, int day, int hour, int minute, string expected)
    {
        string text = ResetFormat.Format(
            new DateTime(year, month, day, hour, minute, 0),
            new DateTime(2026, 11, 28),
            System.Globalization.CultureInfo.GetCultureInfo("en-US"));
        Assert.Equal(expected, text);
    }

    [Fact]
    public void FrenchResetTimesDropAbbreviationDots()
    {
        string text = ResetFormat.Format(
            new DateTime(2026, 12, 1, 1, 0, 0),
            new DateTime(2026, 11, 28),
            System.Globalization.CultureInfo.GetCultureInfo("fr-FR"));
        Assert.Equal("mar 1 déc 01:00", text);
    }

    [Fact]
    public void CurrencyFormattingMatchesCodexBar()
    {
        Assert.Equal("$1,234.50", PluginRuntime.FormatCurrency(1234.5, "USD"));
        Assert.Equal("-€3.10", PluginRuntime.FormatCurrency(-3.1, "eur"));
        Assert.Equal("CN¥12.00", PluginRuntime.FormatCurrency(12, "CNY"));
    }

    private static PluginCatalogEntry Entry(string id) =>
        new(id, id + ".js", id, null, null, null, null, null, false, false, null);

    private static PluginInputs EmptyInputs() =>
        new(new Dictionary<string, string>(), new Dictionary<string, string>(), null);

    private static PluginUsageService CreateService(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        PluginRuntime runtime = new(new HttpClient(new DelegateHandler(respond)), delay: (_, _) => Task.CompletedTask);
        return new PluginUsageService(runtime, (_, _) => new Dictionary<string, string>());
    }

    private static Task<ProviderUsageSnapshot> FetchAsync(
        PluginUsageService service,
        string id,
        Dictionary<string, string> secrets)
    {
        PluginCatalogEntry entry = PluginCatalog.Find(id)!;
        return service.FetchWithInputsAsync(entry, new Dictionary<string, string>(), secrets, null, CancellationToken.None);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
