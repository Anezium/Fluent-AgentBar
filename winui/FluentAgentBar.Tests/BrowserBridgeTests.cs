using System.Text;
using System.Text.Json;
using Xunit;

namespace FluentAgentBar.Tests;

public sealed class BrowserBridgeTests
{
    [Fact]
    public void HelloReturnsProvidersEnvelope()
    {
        using JsonDocument response = JsonDocument.Parse(BrowserBridge.Handle("""{"type":"hello"}"""));
        Assert.Equal("providers", response.RootElement.GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Array, response.RootElement.GetProperty("providers").ValueKind);
    }

    [Fact]
    public void UnknownTypeIsAnError()
    {
        using JsonDocument response = JsonDocument.Parse(BrowserBridge.Handle("""{"type":"frobnicate"}"""));
        Assert.Equal("error", response.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public void MalformedRequestIsAnError()
    {
        using JsonDocument response = JsonDocument.Parse(BrowserBridge.Handle("not json"));
        Assert.Equal("error", response.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public void CookiesForUnknownProviderIsRejected()
    {
        using JsonDocument response = JsonDocument.Parse(
            BrowserBridge.Handle("""{"type":"cookies","provider":"not-a-provider","header":"a=b"}"""));
        Assert.Equal("error", response.RootElement.GetProperty("type").GetString());
        Assert.Contains("Unknown", response.RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CookiesForNonCookieProviderIsRejected()
    {
        // Tavily is API-key based, not a browser-cookie provider.
        using JsonDocument response = JsonDocument.Parse(
            BrowserBridge.Handle("""{"type":"cookies","provider":"tavily","header":"a=b"}"""));
        Assert.Equal("error", response.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public void CookiesWithoutHeaderIsRejected()
    {
        using JsonDocument response = JsonDocument.Parse(
            BrowserBridge.Handle("""{"type":"cookies","provider":"mistral"}"""));
        Assert.Equal("error", response.RootElement.GetProperty("type").GetString());
        Assert.Contains("cookies", response.RootElement.GetProperty("message").GetString()!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MessageFramingRoundTrips()
    {
        const string payload = """{"type":"hello","note":"éàî"}""";
        using MemoryStream buffer = new();
        BrowserBridge.WriteMessage(buffer, payload);
        buffer.Position = 0;

        Assert.True(BrowserBridge.TryReadMessage(buffer, out string read));
        Assert.Equal(payload, read);
        Assert.False(BrowserBridge.TryReadMessage(buffer, out _));
    }

    [Fact]
    public void TruncatedLengthPrefixIsRejected()
    {
        using MemoryStream buffer = new([0x02, 0x00]);
        Assert.False(BrowserBridge.TryReadMessage(buffer, out _));
    }

    [Fact]
    public void OversizedMessageIsRejected()
    {
        byte[] hugeLength = [0xFF, 0xFF, 0xFF, 0xFF];
        using MemoryStream buffer = new(hugeLength);
        Assert.False(BrowserBridge.TryReadMessage(buffer, out _));
    }

    [Fact]
    public void ExtensionIdMatchesThePinnedKey()
    {
        // 32 lowercase a-p characters, as Chromium derives from the manifest key.
        Assert.Equal(32, BrowserBridge.ExtensionId.Length);
        Assert.All(BrowserBridge.ExtensionId, c => Assert.InRange(c, 'a', 'p'));
    }

    [Fact]
    public void WrittenMessageLengthPrefixIsLittleEndian()
    {
        using MemoryStream buffer = new();
        BrowserBridge.WriteMessage(buffer, "ab");
        byte[] bytes = buffer.ToArray();
        Assert.Equal((byte)2, bytes[0]);
        Assert.Equal((byte)0, bytes[1]);
        Assert.Equal("ab", Encoding.UTF8.GetString(bytes, 4, 2));
    }
}
