namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of the pure proxy helpers in packages/plugin-browser/src/proxy.ts:
/// hop-by-hop header stripping, strict URL parsing, and CONNECT/absolute-form target resolution.
/// </summary>
public static class BrowserProxyHttp
{
    public const int MaxPooledOrigins = 64;
    public const int MaxSocketsPerOrigin = 8;
    public const int MaxFreeSocketsPerOrigin = 6;
    public const int IdlePoolSocketTimeoutMs = 30_000;

    public static readonly string[] HopByHopHeaders =
    [
        "connection",
        "keep-alive",
        "proxy-authenticate",
        "proxy-authorization",
        "proxy-connection",
        "te",
        "trailer",
        "transfer-encoding",
        "upgrade",
    ];

    /// <summary>
    /// Remove hop-by-hop headers plus any header named by the Connection header, matching
    /// upstream forwardedHeaders(). Header names are compared case-insensitively.
    /// </summary>
    public static Dictionary<string, string[]> ForwardedHeaders(
        IReadOnlyDictionary<string, string[]> headers)
    {
        var result = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in headers) result[name] = values;

        if (result.TryGetValue("connection", out var connectionValues))
        {
            foreach (var value in connectionValues)
            {
                foreach (var token in value.Split(','))
                {
                    var name = token.Trim().ToLowerInvariant();
                    if (name.Length > 0) result.Remove(name);
                }
            }
        }
        foreach (var name in HopByHopHeaders) result.Remove(name);
        return result;
    }

    /// <summary>Port of parseURL: only http/https/ws/wss without credentials.</summary>
    public static Uri? ParseUrl(string? value)
    {
        if (string.IsNullOrEmpty(value) || !Uri.TryCreate(value, UriKind.Absolute, out var url)) return null;
        if (url.Scheme is not ("http" or "https" or "ws" or "wss")) return null;
        if (!string.IsNullOrEmpty(url.UserInfo)) return null;
        return url;
    }

    /// <summary>Port of target(url): strip IPv6 brackets and resolve the default port.</summary>
    public static (string Host, int Port) Target(Uri url)
    {
        var host = url.Host.TrimStart('[').TrimEnd(']');
        var port = url.IsDefaultPort ? DefaultPort(url.Scheme) : url.Port;
        return (string.IsNullOrEmpty(host) ? "invalid" : host, port);
    }

    /// <summary>
    /// Port of parseRawHostPort: for CONNECT requests the raw authority is prefixed with
    /// "https://"; invalid inputs yield ("invalid", 0).
    /// </summary>
    public static (string Host, int Port) ParseRawHostPort(string? rawUrl, bool connectMethod)
    {
        var url = ParseUrl(connectMethod ? "https://" + (rawUrl ?? "") : rawUrl);
        if (url is null) return ("invalid", 0);
        var host = url.Host.TrimStart('[').TrimEnd(']');
        var port = url.IsDefaultPort ? DefaultPort(url.Scheme) : url.Port;
        return (string.IsNullOrEmpty(host) ? "invalid" : host,
            port is >= 1 and <= 65535 ? port : 0);
    }

    private static int DefaultPort(string scheme) => scheme switch
    {
        "https" or "wss" => 443,
        _ => 80,
    };
}
