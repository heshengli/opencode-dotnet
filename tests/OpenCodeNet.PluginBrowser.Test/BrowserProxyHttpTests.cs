using Xunit;

namespace OpenCodeNet.PluginBrowser.Test;

public class BrowserProxyHttpTests
{
    private static Dictionary<string, string[]> Headers(params (string Name, string[] Values)[] entries)
    {
        var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in entries) map[name] = values;
        return map;
    }

    [Fact]
    public void ForwardedHeadersStripsHopByHopAndConnectionNamedHeaders()
    {
        var result = BrowserProxyHttp.ForwardedHeaders(Headers(
            ("host", ["example.com"]),
            ("connection", ["keep-alive, x-custom"]),
            ("x-custom", ["secret"]),
            ("keep-alive", ["timeout=5"]),
            ("proxy-authorization", ["basic abc"]),
            ("upgrade", ["websocket"]),
            ("x-forwarded-for", ["127.0.0.1"])));

        Assert.Equal(["example.com"], result["host"]);
        Assert.Equal(["127.0.0.1"], result["x-forwarded-for"]);
        Assert.False(result.ContainsKey("connection"));
        Assert.False(result.ContainsKey("x-custom"));
        Assert.False(result.ContainsKey("keep-alive"));
        Assert.False(result.ContainsKey("proxy-authorization"));
        Assert.False(result.ContainsKey("upgrade"));
    }

    [Theory]
    [InlineData("http://example.com/a", true)]
    [InlineData("https://example.com", true)]
    [InlineData("ws://example.com/socket", true)]
    [InlineData("wss://example.com/socket", true)]
    [InlineData("ftp://example.com", false)]
    [InlineData("http://user:pass@example.com", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("not a url", false)]
    public void ParseUrlAllowsOnlyHttpFamilyWithoutCredentials(string value, bool accepted)
        => Assert.Equal(accepted, BrowserProxyHttp.ParseUrl(value) is not null);

    [Theory]
    [InlineData("http://example.com", "example.com", 80)]
    [InlineData("https://example.com", "example.com", 443)]
    [InlineData("ws://example.com:9000", "example.com", 9000)]
    [InlineData("wss://[::1]:8443", "::1", 8443)]
    public void TargetStripsBracketsAndResolvesPort(string value, string host, int port)
    {
        var (actualHost, actualPort) = BrowserProxyHttp.Target(BrowserProxyHttp.ParseUrl(value)!);
        Assert.Equal(host, actualHost);
        Assert.Equal(port, actualPort);
    }

    [Theory]
    [InlineData("example.com", true, "example.com", 443)]
    [InlineData("example.com:8080", true, "example.com", 8080)]
    [InlineData("[::1]:8443", true, "::1", 8443)]
    [InlineData("http://example.com/a", false, "example.com", 80)]
    [InlineData("https://example.com", false, "example.com", 443)]
    [InlineData("not a url", false, "invalid", 0)]
    [InlineData("http://user@example.com/", false, "invalid", 0)]
    [InlineData("ftp://example.com", false, "invalid", 0)]
    public void ParseRawHostPortHandlesConnectAndAbsoluteForms(
        string raw, bool connect, string host, int port)
    {
        var (actualHost, actualPort) = BrowserProxyHttp.ParseRawHostPort(raw, connect);
        Assert.Equal(host, actualHost);
        Assert.Equal(port, actualPort);
    }
}
