using System.Net;
using System.Text;
using Xunit;

namespace FluentAgentBar.Tests;

public sealed class DevinMistralPluginTests
{
    [Fact]
    public async Task DevinReadsDailyAndWeeklyQuotaWithManualToken()
    {
        List<HttpRequestMessage> requests = [];
        using PluginUsageService service = CreateService(request =>
        {
            requests.Add(request);
            return Json(HttpStatusCode.OK, """
                {"daily_percentage":0.25,"daily_reset_at":"2026-11-29T00:00:00Z",
                 "weekly_percentage":60,"weekly_reset_at":1764979200,
                 "plan_name":"team_pro","overage_balance_cents":1250}
                """);
        });

        ProviderUsageSnapshot snapshot = await FetchAsync(
            service,
            "devin",
            settings: new() { ["DEVIN_ORGANIZATION"] = "org_ABC123" },
            secrets: new() { ["DEVIN_BEARER_TOKEN"] = "Authorization: Bearer eyJtoken" });

        HttpRequestMessage request = Assert.Single(requests);
        Assert.Equal("https://app.devin.ai/api/org_ABC123/billing/quota/usage", request.RequestUri!.ToString());
        Assert.Equal("Bearer eyJtoken", request.Headers.Authorization!.ToString());
        Assert.Equal("org_ABC123", request.Headers.GetValues("x-cog-org-id").Single());
        ProviderQuotaGroup group = snapshot.Groups[0];
        Assert.Equal(["Daily", "Weekly"], group.Windows.Select(window => window.Label));
        Assert.Equal([75, 40], group.Windows.Select(window => window.RemainingPercent));
        Assert.Equal(DateTimeOffset.Parse("2026-11-29T00:00:00Z"), group.Windows[0].ResetAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1764979200), group.Windows[1].ResetAt);
        Assert.Equal("Team Pro", snapshot.Plan);
        Assert.Contains(snapshot.Groups, detail => detail.Rows.Contains(new ProviderDetailRow("Balance", "$12.50")));
    }

    [Fact]
    public async Task DevinSlugFallsBackThroughCandidatePaths()
    {
        List<string> paths = [];
        using PluginUsageService service = CreateService(request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return paths.Count < 2
                ? Json(HttpStatusCode.NotFound, "{}")
                : Json(HttpStatusCode.OK, """{"quota":{"weekly":{"used":3,"limit":12}}}""");
        });

        ProviderUsageSnapshot snapshot = await FetchAsync(
            service,
            "devin",
            settings: new() { ["DEVIN_ORGANIZATION"] = "https://app.devin.ai/org/acme/settings" },
            secrets: new() { ["DEVIN_BEARER_TOKEN"] = "tok" });

        Assert.Equal(["/api/org/acme/billing/quota/usage", "/api/acme/billing/quota/usage"], paths);
        Assert.Equal(75, snapshot.Groups[0].Windows.Single().RemainingPercent);
    }

    [Fact]
    public async Task DevinAuth1OrganizationErrorAsksForTheInternalId()
    {
        using PluginUsageService service = CreateService(_ =>
            Json(HttpStatusCode.Forbidden, """{"detail":"No organizations found for auth1 user"}"""));

        ProviderLoginRequiredException error = await Assert.ThrowsAsync<ProviderLoginRequiredException>(() => FetchAsync(
            service,
            "devin",
            settings: new() { ["DEVIN_ORGANIZATION"] = "acme" },
            secrets: new() { ["DEVIN_BEARER_TOKEN"] = "tok" }));
        Assert.Contains("x-cog-org-id", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DevinTriesDetectedOrganizationsUntilOneIsAccepted()
    {
        List<(string Path, string? OrgHeader)> attempts = [];
        using PluginUsageService service = CreateService(request =>
        {
            string? orgHeader = request.Headers.TryGetValues("x-cog-org-id", out IEnumerable<string>? values) ? values.Single() : null;
            attempts.Add((request.RequestUri!.AbsolutePath, orgHeader));
            return request.RequestUri.AbsolutePath == "/api/org/team-x/billing/quota/usage" && orgHeader is null
                ? Json(HttpStatusCode.OK, """{"weekly_percentage":20}""")
                : Json(HttpStatusCode.Forbidden, """{"detail":"No organizations found for auth1 user"}""");
        });

        ProviderUsageSnapshot snapshot = await FetchAsync(
            service,
            "devin",
            settings: new()
            {
                ["DEVIN_ORG_CANDIDATES"] = """[{"slug":null,"id":"org-stale0000000"},{"slug":"team-x","id":null}]"""
            },
            secrets: new() { ["DEVIN_BEARER_TOKEN"] = "auth1_token" });

        Assert.Equal(80, snapshot.Groups[0].Windows.Single().RemainingPercent);
        Assert.Equal(
            [
                ("/api/org-stale0000000/billing/quota/usage", "org-stale0000000"),
                ("/api/organizations/org-stale0000000/billing/quota/usage", "org-stale0000000"),
                ("/api/org/team-x/billing/quota/usage", (string?)null)
            ],
            attempts);
    }

    [Fact]
    public async Task DevinReportsWhenNoDetectedOrganizationIsAccepted()
    {
        using PluginUsageService service = CreateService(_ =>
            Json(HttpStatusCode.Forbidden, """{"detail":"No organizations found for auth1 user"}"""));

        ProviderLoginRequiredException error = await Assert.ThrowsAsync<ProviderLoginRequiredException>(() => FetchAsync(
            service,
            "devin",
            settings: new() { ["DEVIN_ORG_CANDIDATES"] = """[{"slug":"a","id":"org-aaaaaaaa1"}]""" },
            secrets: new() { ["DEVIN_BEARER_TOKEN"] = "tok" }));
        Assert.Contains("any detected organization", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DevinWithoutOrganizationIsLoginRequired()
    {
        using PluginUsageService service = CreateService(_ => Json(HttpStatusCode.OK, "{}"));

        await Assert.ThrowsAsync<ProviderLoginRequiredException>(() => FetchAsync(
            service, "devin", settings: [], secrets: new() { ["DEVIN_BEARER_TOKEN"] = "tok" }));
    }

    private const string MistralBilling = """
        {"currency":"EUR","currency_symbol":"€",
         "completion":{"models":{"mistral-large::x":{
           "input":[{"event_type":"completion","billing_metric":"tokens_in","billing_group":"large","value":1000000,"timestamp":"2026-11-02T00:00:00Z"}],
           "output":[{"event_type":"completion","billing_metric":"tokens_out","billing_group":"large","value":200000,"value_paid":100000,"timestamp":"2026-11-02T00:00:00Z"}]}}},
         "prices":[{"event_type":"completion","billing_metric":"tokens_in","billing_group":"large","price":"0.000002"},
                   {"event_type":"completion","billing_metric":"tokens_out","billing_group":"large","price":"0.000006"}]}
        """;

    private const string MistralSubscriptionPage =
        "<html><script>self.__next_f.push([1,\"5:[\\\"$\\\",\\\"div\\\",null,{\\\"budget\\\":{\\\"api_budget\\\":{\\\"usage_percentage\\\":40,\\\"initial_budget\\\":10,\\\"currency\\\":\\\"eur\\\",\\\"reset_at\\\":\\\"2026-12-01T00:00:00Z\\\"},\\\"vibe_budget\\\":{\\\"usage_percentage\\\":10,\\\"initial_budget\\\":20,\\\"currency\\\":\\\"EUR\\\"}}}]\\n\"])</script></html>";

    [Fact]
    public async Task MistralCombinesSpendAllowancesAndCredits()
    {
        List<HttpRequestMessage> requests = [];
        using PluginUsageService service = CreateService(request =>
        {
            requests.Add(request);
            return request.RequestUri!.AbsolutePath switch
            {
                "/api/billing/v2/usage" => Json(HttpStatusCode.OK, MistralBilling.Replace("2026-11-02", RecentDay.ToString("yyyy-MM-dd"))),
                "/subscription" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(MistralSubscriptionPage, Encoding.UTF8, "text/html")
                },
                "/api/billing/credits" => Json(HttpStatusCode.OK,
                    """{"wallet_amount":15,"credit_notes_amount":5,"ongoing_usage_balance":2.5,"currency":"EUR"}"""),
                _ => Json(HttpStatusCode.NotFound, "{}")
            };
        });

        ProviderUsageSnapshot snapshot = await FetchAsync(
            service,
            "mistral",
            settings: [],
            secrets: new() { [PluginUsageService.CookieHeaderKey] = "ory_session_abc=s1; csrftoken=c1; other=x" });

        HttpRequestMessage usage = requests.First(request => request.RequestUri!.AbsolutePath == "/api/billing/v2/usage");
        Assert.StartsWith("month=", usage.RequestUri!.Query.TrimStart('?'), StringComparison.Ordinal);
        Assert.Equal("c1", usage.Headers.GetValues("X-CSRFTOKEN").Single());
        Assert.Contains("ory_session_abc=s1", usage.Headers.GetValues("Cookie").Single(), StringComparison.Ordinal);
        Assert.DoesNotContain(requests, request => request.RequestUri!.Host == "console.mistral.ai");

        ProviderQuotaGroup bars = snapshot.Groups[0];
        Assert.Equal(["Included API", "Monthly Plan"], bars.Windows.Select(window => window.Label));
        Assert.Equal([60, 90], bars.Windows.Select(window => window.RemainingPercent));
        List<ProviderDetailRow> rows = snapshot.Groups.SelectMany(group => group.Rows).ToList();
        // 1M input * 0.000002 + 100k paid output * 0.000006 = 2.6
        Assert.Contains(new ProviderDetailRow("API spend", "€2.60"), rows);
        Assert.Contains(new ProviderDetailRow("Input tokens", "1M"), rows);
        Assert.Contains(new ProviderDetailRow("Output tokens", "200K"), rows);
        Assert.Contains(new ProviderDetailRow("Included API", "€4.00 / €10.00"), rows);
        Assert.Contains(new ProviderDetailRow("Credits", "€17.50"), rows);

        // The billing timestamps feed the history chart (in euros).
        Assert.Equal("€", snapshot.CurrencySymbol);
        ProviderDailyUsage day = snapshot.Daily.Single(entry => entry.Date == RecentDay);
        Assert.Equal((1_000_000L, 200_000L), (day.InputTokens, day.OutputTokens));
        Assert.Equal(2.6, day.Cost, 6);
    }

    [Fact]
    public async Task MistralFallsBackToConsoleVibeUsage()
    {
        List<HttpRequestMessage> requests = [];
        using PluginUsageService service = CreateService(request =>
        {
            requests.Add(request);
            return request.RequestUri!.Host == "console.mistral.ai"
                ? Json(HttpStatusCode.OK, """[{"result":{"data":{"json":{"usage_percentage":35,"reset_at":"2026-12-01T00:00:00Z"}}}}]""")
                : request.RequestUri.AbsolutePath == "/api/billing/v2/usage"
                    ? Json(HttpStatusCode.OK, """{"currency":"EUR"}""")
                    : Json(HttpStatusCode.NotFound, "{}");
        });

        ProviderUsageSnapshot snapshot = await FetchAsync(
            service,
            "mistral",
            settings: [],
            secrets: new() { [PluginUsageService.CookieHeaderKey] = "ory_session_abc=s1; csrftoken=c1; other=x" });

        HttpRequestMessage console = requests.Single(request => request.RequestUri!.Host == "console.mistral.ai");
        Assert.Equal("csrftoken=c1; ory_session_abc=s1", console.Headers.GetValues("Cookie").Single());
        ProviderQuotaWindow vibe = snapshot.Groups[0].Windows.Single();
        Assert.Equal("Monthly Plan", vibe.Label);
        Assert.Equal(65, vibe.RemainingPercent);
    }

    [Fact]
    public async Task MistralLoginRedirectIsNotFollowedAndMeansExpiredSession()
    {
        List<Uri> requested = [];
        using PluginUsageService service = CreateService(request =>
        {
            requested.Add(request.RequestUri!);
            HttpResponseMessage redirect = new(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://auth.mistral.ai/self-service/login/browser");
            return redirect;
        });

        await Assert.ThrowsAsync<ProviderLoginRequiredException>(() => FetchAsync(
            service,
            "mistral",
            settings: [],
            secrets: new() { [PluginUsageService.CookieHeaderKey] = "ory_session_abc=s1" }));
        Assert.DoesNotContain(requested, uri => uri.Host == "auth.mistral.ai");
    }

    [Fact]
    public async Task MistralCookieWithoutSessionIsLoginRequired()
    {
        using PluginUsageService service = CreateService(_ => Json(HttpStatusCode.OK, "{}"));

        ProviderLoginRequiredException error = await Assert.ThrowsAsync<ProviderLoginRequiredException>(() => FetchAsync(
            service,
            "mistral",
            settings: [],
            secrets: new() { [PluginUsageService.CookieHeaderKey] = "csrftoken=c1" }));
        Assert.Contains("ory_session_", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RedirectsWithinDeclaredOriginsAreFollowed()
    {
        List<string> paths = [];
        using PluginUsageService service = CreateService(request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath == "/api/org_X/billing/quota/usage")
            {
                HttpResponseMessage redirect = new(HttpStatusCode.TemporaryRedirect);
                redirect.Headers.Location = new Uri("/api/v2/quota", UriKind.Relative);
                return redirect;
            }

            return Json(HttpStatusCode.OK, """{"weekly_percentage":10}""");
        });

        ProviderUsageSnapshot snapshot = await FetchAsync(
            service,
            "devin",
            settings: new() { ["DEVIN_ORGANIZATION"] = "org_X" },
            secrets: new() { ["DEVIN_BEARER_TOKEN"] = "tok" });

        Assert.Equal(["/api/org_X/billing/quota/usage", "/api/v2/quota"], paths);
        Assert.Equal(90, snapshot.Groups[0].Windows.Single().RemainingPercent);
    }

    // Two days back keeps the bucket inside the seven-day chart whatever the time zone.
    private static readonly DateTime RecentDay = DateTime.Today.AddDays(-2);

    private static PluginUsageService CreateService(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        PluginRuntime runtime = new(new HttpClient(new DelegateHandler(respond)), delay: (_, _) => Task.CompletedTask);
        return new PluginUsageService(runtime, (_, _) => new Dictionary<string, string>());
    }

    private static Task<ProviderUsageSnapshot> FetchAsync(
        PluginUsageService service,
        string id,
        Dictionary<string, string> settings,
        Dictionary<string, string> secrets)
    {
        return service.FetchWithInputsAsync(PluginCatalog.Find(id)!, settings, secrets, null, CancellationToken.None);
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
