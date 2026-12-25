namespace OpenCodeNet.Protocol;

/// <summary>一个 HttpApiEndpoint 的传输契约（上游 groups/*.ts）。</summary>
public sealed record EndpointDescriptor(
    string Id,
    string Method,
    string Path,
    string Group,
    string Summary,
    IReadOnlyList<string> ErrorTags)
{
    /// <summary>URL 位于 <c>/api/experimental</c> 之下则归入 experimental 客户端命名空间（上游 client.ts clientNamespace）。</summary>
    public bool IsExperimental => EndpointCatalog.ClientNamespace(Path) == "experimental";

    /// <summary>
    /// OpenAPI operationId（上游 groups/*.ts 的 HttpApiEndpoint id + OpenApi.annotations(identifier) 覆盖 +
    /// experimental 路径前缀）。与 <see cref="openapi.json"/> 214 个 operationId 完全一致。
    /// </summary>
    public string OperationId => EndpointCatalog.OpenApiOperationId(Method, Id, Path);

    /// <summary>是否为 SSE 事件订阅端点。</summary>
    public bool IsSse => Id == "event.subscribe";

    /// <summary>是否为 WebSocket 升级端点（上游 promiseOmitEndpoints / effectOmitEndpoints）。</summary>
    public bool IsWebSocket => EndpointCatalog.PromiseOmitEndpoints.Contains(Id);

    /// <summary>端点路径中的 <c>:param</c> 名称列表。</summary>
    public IReadOnlyList<string> PathParameters => EndpointCatalog.ParamsOf(Path);
}

/// <summary>路由匹配结果，含路径参数与尾部通配符捕获。</summary>
public sealed record MatchedEndpoint(EndpointDescriptor Endpoint, IReadOnlyDictionary<string, string> Parameters, string? Wildcard);

public static partial class EndpointCatalog
{
    /// <summary>上游 client.ts groupNames：HttpApiGroup 内部名 → 客户端分组名。</summary>
    public static IReadOnlyDictionary<string, string> GroupNames { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["server.server"] = "server",
        ["server.debug"] = "debug",
        ["server.migration"] = "migration",
        ["server.location"] = "location",
        ["server.agent"] = "agent",
        ["server.plugin"] = "plugin",
        ["server.session"] = "session",
        ["server.message"] = "message",
        ["server.model"] = "model",
        ["server.generate"] = "generate",
        ["server.voice"] = "voice",
        ["server.provider"] = "provider",
        ["server.integration"] = "integration",
        ["server.websearch"] = "websearch",
        ["server.usage"] = "usage",
        ["server.flag"] = "flag",
        ["server.credential"] = "credential",
        ["server.form"] = "form",
        ["server.permission"] = "permission",
        ["server.fs"] = "file",
        ["server.command"] = "command",
        ["server.skill"] = "skill",
        ["server.rpc"] = "rpc",
        ["server.event"] = "event",
        ["server.pty"] = "pty",
        ["server.experimental"] = "experimental",
        ["server.shell"] = "shell",
        ["server.mcp"] = "mcp",
        ["server.reference"] = "reference",
        ["server.project"] = "project",
        ["server.worktree"] = "worktree",
        ["server.vcs"] = "vcs",
        ["server.config"] = "config",
    };

    /// <summary>旧版客户端方法路径别名，下一 minor 版本前保留（上游 client.ts deprecatedClientPaths）。</summary>
    public static HashSet<string> DeprecatedClientPaths { get; } = new(StringComparer.Ordinal)
    {
        "config.update", "file.unwatch", "file.watch", "file.write",
        "generate.decisions", "generate.image", "generate.text",
        "integration.wellknown.add", "mcp.add", "mcp.client.token", "mcp.connect",
        "mcp.disconnect", "mcp.remove", "migration.v1.status", "session.export",
        "session.import", "session.instructions.entry.list", "session.instructions.entry.put",
        "session.instructions.entry.remove", "session.log", "session.skill",
        "session.stats", "session.wait", "usage.limits", "voice.models", "voice.session",
    };

    /// <summary>不生成 Promise 客户端的 WebSocket 端点。</summary>
    public static HashSet<string> PromiseOmitEndpoints { get; } = new(StringComparer.Ordinal)
    {
        "pty.connect", "persistentPty.connect", "mcp.client", "machine.link", "generate.textLegacy",
    };

    /// <summary>不生成 Effect 客户端的流式/二进制/WebSocket 端点。</summary>
    public static HashSet<string> EffectOmitEndpoints { get; } = new(StringComparer.Ordinal)
    {
        "fs.read", "fs.write", "media.get", "artifacts.view", "skill.file",
        "pty.connect", "persistentPty.connect", "mcp.client", "machine.link", "generate.textLegacy",
    };

    private sealed class CompiledRoute
    {
        public required EndpointDescriptor Endpoint { get; init; }
        public required string[] Segments { get; init; }
        public required bool Wildcard { get; init; }
    }

    /// <summary>
    /// 延迟初始化的派生索引：partial 类多个文件的静态字段初始化顺序不保证 All 先赋值，
    /// 放在嵌套类的静态构造中可确保首次访问索引时 All 已就绪。
    /// </summary>
    private static class Cache
    {
        public static readonly Dictionary<string, EndpointDescriptor> ById =
            All!.ToDictionary(e => e.Id, StringComparer.Ordinal);

        public static readonly Dictionary<string, List<EndpointDescriptor>> ByGroup =
            All!.GroupBy(e => e.Group, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        public static readonly CompiledRoute[] Routes = All!.Select(e => new CompiledRoute
        {
            Endpoint = e,
            Segments = SplitPath(e.Path),
            Wildcard = e.Path.EndsWith("/*", StringComparison.Ordinal),
        }).ToArray();
    }

    public static EndpointDescriptor? ById(string id) => Cache.ById.TryGetValue(id, out var e) ? e : null;

    public static IReadOnlyList<EndpointDescriptor> ByGroup(string group) =>
        Cache.ByGroup.TryGetValue(group, out var list) ? list : [];

    public static IReadOnlyList<string> Groups => Cache.ByGroup.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

    /// <summary>客户端命名空间：实验性端点归入 <c>experimental</c>，其余为稳定 API（上游 clientNamespace）。</summary>
    public static string? ClientNamespace(string path) =>
        path == "/api/experimental" || path.StartsWith("/api/experimental/", StringComparison.Ordinal)
            ? "experimental"
            : null;

    /// <summary>
    /// 上游 groups/*.ts 中以 <c>OpenApi.annotations({ identifier })</c> 显式覆写 operationId 的端点
    /// （相对 HttpApiEndpoint id）。其余 experimental 路径自动加 <c>experimental.</c> 前缀。
    /// </summary>
    private static readonly Dictionary<string, string> OpenApiIdentifierOverrides = new(StringComparer.Ordinal)
    {
        ["GET /api/session/:sessionID/message/:messageID"] = "session.message.get",
        ["GET /api/session/:sessionID/message"] = "session.message.list",
        ["POST /api/experimental/client-mcp/token"] = "experimental.mcp.client.token",
        ["POST /api/pty/:ptyID/connect-token"] = "pty.connect.token",
        ["GET /api/debug/location"] = "debug.location.list",
    };

    /// <summary>解析上游 OpenAPI operationId：显式注解优先，其次 experimental 路径自动前缀。</summary>
    public static string OpenApiOperationId(string method, string id, string path)
    {
        if (OpenApiIdentifierOverrides.TryGetValue($"{method.ToUpperInvariant()} {path}", out var overridden))
            return overridden;
        return ClientNamespace(path) == "experimental" && !id.StartsWith("experimental.", StringComparison.Ordinal)
            ? "experimental." + id
            : id;
    }

    /// <summary>解析 <c>:name</c> 路径参数名。</summary>
    internal static IReadOnlyList<string> ParamsOf(string path) =>
        SplitPath(path).Where(s => s.StartsWith(':'))
            .Select(s => s[1..]).ToArray();

    private static string[] SplitPath(string path) =>
        path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>按 HTTP 方法与路径匹配端点，提取 <c>:param</c> 及尾部 <c>*</c> 捕获。</summary>
    public static MatchedEndpoint? Match(string method, string path)
    {
        var segments = SplitPath(path.Split('?', '#')[0]);
        foreach (var route in Cache.Routes)
        {
            if (!string.Equals(route.Endpoint.Method, method, StringComparison.OrdinalIgnoreCase)) continue;
            var routeSegments = route.Segments;
            var fixedCount = route.Wildcard ? routeSegments.Length - 1 : routeSegments.Length;
            if (segments.Length < fixedCount) continue;
            if (route.Wildcard)
            {
                if (routeSegments[fixedCount] != "*") continue;
            }
            else if (segments.Length != fixedCount) continue;

            var matched = true;
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < fixedCount; i++)
            {
                var pattern = routeSegments[i];
                if (pattern.StartsWith(':'))
                    parameters[pattern[1..]] = Uri.UnescapeDataString(segments[i]);
                else if (!string.Equals(pattern, segments[i], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }
            if (!matched) continue;
            string? wildcard = route.Wildcard && segments.Length > fixedCount
                ? string.Join("/", segments.Skip(fixedCount))
                : null;
            return new MatchedEndpoint(route.Endpoint, parameters, wildcard);
        }
        return null;
    }
}
