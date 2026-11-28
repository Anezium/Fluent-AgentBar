using Xunit;

namespace FluentAgentBar.Tests;

public sealed class DevinSessionParserTests
{
    private const string Auth1Token = "auth1_abcdefghijklmnopqrstuvwxyz0123";

    [Fact]
    public void ReadsAuth1TokenAndExternalOrgMapping()
    {
        DevinSessionParser.Session? session = DevinSessionParser.Parse(new Dictionary<string, string>
        {
            ["devin-auth1_session"] = $$"""{"token":"{{Auth1Token}}"}""",
            ["last-internal-org-for-external-org-v1-acme"] = "\"org_ABCDEF123456\"",
            ["unrelated"] = "x"
        });

        Assert.NotNull(session);
        Assert.Equal(Auth1Token, session!.Token);
        Assert.Equal("org/acme", session.Organization);
        Assert.Equal("org_ABCDEF123456", session.InternalOrganizationId);
        Assert.Equal("org_ABCDEF123456", DevinSessionParser.OrganizationSetting(session));
    }

    [Fact]
    public void CollectsEveryOrganizationCandidateCompletePairsFirst()
    {
        DevinSessionParser.Session? session = DevinSessionParser.Parse(new Dictionary<string, string>
        {
            ["devin-auth1_session"] = $$"""{"token":"{{Auth1Token}}"}""",
            ["cache-org_LONELY12345"] = "{}",
            ["post-auth-org_name-team-x"] = """{"orgName":"team-x","internalOrgId":"org-ZZZZ99999999"}""",
            ["last-internal-org-for-external-org-v1-solo"] = "null"
        });

        Assert.Equal(
            [
                new DevinSessionParser.OrganizationCandidate("team-x", "org-ZZZZ99999999"),
                new DevinSessionParser.OrganizationCandidate("solo", null),
                new DevinSessionParser.OrganizationCandidate(null, "org_LONELY12345")
            ],
            session!.Candidates);
    }

    [Fact]
    public void FallsBackToAuth0AccessToken()
    {
        DevinSessionParser.Session? session = DevinSessionParser.Parse(new Dictionary<string, string>
        {
            ["@@auth0spajs@@::client::aud::scope"] =
                """{"body":{"access_token":"eyJhbGciOiJSUzI1NiJ9.payload.signature"}}"""
        });

        Assert.Equal("eyJhbGciOiJSUzI1NiJ9.payload.signature", session?.Token);
        Assert.Null(session?.Organization);
    }

    [Fact]
    public void InfersOrganizationFromRecordsWhenNoMappingKey()
    {
        DevinSessionParser.Session? session = DevinSessionParser.Parse(new Dictionary<string, string>
        {
            ["devin-auth1_session"] = $$"""{"token":"{{Auth1Token}}"}""",
            ["post-auth-org_name-team-x"] = """{"orgName":"team-x","internalOrgId":"org-ZZZZ99999999"}"""
        });

        Assert.Equal("org/team-x", session?.Organization);
        Assert.Equal("org-ZZZZ99999999", session?.InternalOrganizationId);
    }

    [Fact]
    public void SlugIsUsedWhenNoInternalIdIsKnown()
    {
        DevinSessionParser.Session session = new(Auth1Token, "org/acme", null);
        Assert.Equal("acme", DevinSessionParser.OrganizationSetting(session));
    }

    [Fact]
    public void NoTokenMeansNoSession()
    {
        Assert.Null(DevinSessionParser.Parse(new Dictionary<string, string>
        {
            ["last-internal-org-for-external-org-v1-acme"] = "org_ABCDEF123456",
            ["devin-auth1_session"] = """{"token":"short"}"""
        }));
    }

    [Theory]
    [InlineData("devin-auth1_session", true)]
    [InlineData("@@auth0spajs@@::abc", true)]
    [InlineData("last-internal-org-for-external-org-v1-acme", true)]
    [InlineData("post-auth-org_name-acme", true)]
    [InlineData("cache-org_ABCDEFGH1", true)]
    [InlineData("theme", false)]
    [InlineData("recent-chats", false)]
    public void OnlySessionAndOrganizationKeysAreRelevant(string key, bool relevant)
    {
        Assert.Equal(relevant, DevinSessionParser.IsRelevantKey(key));
    }

    [Fact]
    public void BridgeRejectsLocalStorageForOtherProviders()
    {
        string response = BrowserBridge.Handle("""{"type":"localStorage","provider":"mistral","entries":{}}""");
        Assert.Contains("\"error\"", response, StringComparison.Ordinal);
    }
}
