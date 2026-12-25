using System.Text.Json;

namespace OpenCodeNet.Protocol;

/// <summary>中间件身份（上游 api.ts / client.ts 的 Context.Key 注入位）。</summary>
public enum MiddlewareKind
{
    Authorization,
    SchemaError,
    Location,
    SessionLocation,
    FormLocation,
}

/// <summary>一个 HttpApiGroup 的视图及其挂载的中间件。</summary>
public sealed record ProtocolGroup(
    string Name,
    IReadOnlyList<EndpointDescriptor> Endpoints,
    IReadOnlyList<MiddlewareKind> Middleware)
{
    public string? ClientName => EndpointCatalog.GroupNames.GetValueOrDefault(Name);
}

/// <summary>
/// 上游 api.ts 的 <c>makeApi</c> / <c>makeDefaultApi</c> 与 client.ts 的 <c>ClientApi</c> 等价模型：
/// 顶层始终挂载 Authorization + SchemaErrorMiddleware，按组注入 location / form / session 中间件，
/// 并生成 OpenAPI 3.0 契约摘要。
/// </summary>
public sealed class ProtocolApi
{
    public const string Title = "opencode HttpApi";
    public const string Version = "0.0.1";
    public const string Description = "Experimental HttpApi surface for selected instance routes.";

    /// <summary>接收 location 中间件的组（上游 api.ts LocationGroups）。</summary>
    public static readonly HashSet<string> LocationMiddlewareGroups = new(StringComparer.Ordinal)
    {
        "server.agent", "server.plugin", "server.model", "server.provider", "server.integration",
        "server.websearch", "server.usage", "server.flag", "server.fs", "server.command",
        "server.skill", "server.rpc", "server.shell", "server.reference", "server.vcs", "server.config",
        "server.location", "server.pty", "server.mcp", "server.form",
    };

    /// <summary>接收 session location 中间件的组（上游 api.ts SessionGroups / MixedMiddlewareGroups）。</summary>
    public static readonly HashSet<string> SessionLocationMiddlewareGroups = new(StringComparer.Ordinal)
    {
        "server.session", "server.permission",
    };

    public IReadOnlyList<ProtocolGroup> Groups { get; }
    public IReadOnlyList<MiddlewareKind> TopLevelMiddleware { get; } =
        [MiddlewareKind.Authorization, MiddlewareKind.SchemaError];

    public ProtocolApi(IEnumerable<string>? groupNames = null)
    {
        var names = groupNames?.ToArray() ?? EndpointCatalog.Groups;
        Groups = names.Select(BuildGroup).ToArray();
    }

    private static ProtocolGroup BuildGroup(string name)
    {
        var middleware = new List<MiddlewareKind>();
        if (LocationMiddlewareGroups.Contains(name)) middleware.Add(MiddlewareKind.Location);
        if (SessionLocationMiddlewareGroups.Contains(name)) middleware.Add(MiddlewareKind.SessionLocation);
        if (name == "server.session") middleware.Add(MiddlewareKind.FormLocation);
        return new ProtocolGroup(name, EndpointCatalog.ByGroup(name), middleware);
    }

    /// <summary>上游 makeDefaultApi：按默认中间件布局构造完整 API。</summary>
    public static ProtocolApi MakeDefaultApi() => new();

    /// <summary>上游 makeApi：用自定义事件组名（definitions 驱动）构造 API。</summary>
    public static ProtocolApi MakeApi(string eventGroup = "server.event") =>
        new(EndpointCatalog.Groups.Append(eventGroup).Distinct(StringComparer.Ordinal));

    public ProtocolGroup? Group(string name) => Groups.FirstOrDefault(g => g.Name == name);

    public IReadOnlyList<EndpointDescriptor> Endpoints => Groups.SelectMany(g => g.Endpoints).ToArray();

    /// <summary>生成 OpenAPI 3.0 契约摘要（info / paths / operationId / summary / tags / responses）。</summary>
    public string ToOpenApiJson()
    {
        var paths = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (var group in Groups)
        foreach (var endpoint in group.Endpoints)
        {
            if (!paths.TryGetValue(endpoint.Path, out var item))
                paths[endpoint.Path] = item = new Dictionary<string, object>(StringComparer.Ordinal);
            var operation = new Dictionary<string, object>
            {
                ["operationId"] = endpoint.OperationId,
                ["tags"] = new[] { group.ClientName ?? group.Name },
                ["responses"] = BuildResponses(endpoint),
            };
            if (!string.IsNullOrEmpty(endpoint.Summary)) operation["summary"] = endpoint.Summary;
            if (endpoint.PathParameters.Count > 0)
                operation["parameters"] = endpoint.PathParameters.Select(p => new Dictionary<string, object>
                {
                    ["name"] = p, ["in"] = "path", ["required"] = true, ["schema"] = new { type = "string" },
                }).ToArray();
            item[endpoint.Method.ToLowerInvariant()] = operation;
        }
        var doc = new Dictionary<string, object>
        {
            ["openapi"] = "3.0.3",
            ["info"] = new { title = Title, version = Version, description = Description },
            ["paths"] = paths,
        };
        return JsonSerializer.Serialize(doc);
    }

    private static Dictionary<string, object> BuildResponses(EndpointDescriptor endpoint)
    {
        var responses = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["200"] = new { description = endpoint.IsSse ? "SSE event stream" : "Success" },
        };
        foreach (var tag in endpoint.ErrorTags)
        {
            var def = ProtocolErrorCatalog.ByTag(tag);
            if (def is null) continue;
            responses[def.HttpStatus.ToString()] = new
            {
                description = tag,
                content = new Dictionary<string, object>
                {
                    ["application/json"] = new { schema = new { type = "object", title = tag } },
                },
            };
        }
        return responses;
    }
}

/// <summary>middleware/* 的声明式描述：每个中间件仅允许抛出特定领域错误。</summary>
public static class ProtocolMiddleware
{
    public static IReadOnlyList<MiddlewareKind> All { get; } =
        [MiddlewareKind.Authorization, MiddlewareKind.SchemaError, MiddlewareKind.Location,
         MiddlewareKind.SessionLocation, MiddlewareKind.FormLocation];

    public static IReadOnlyList<string> ErrorsOf(MiddlewareKind kind) => kind switch
    {
        MiddlewareKind.Authorization => ["UnauthorizedError"],
        MiddlewareKind.SchemaError => ["InvalidRequestError"],
        MiddlewareKind.Location => ["LocationNotFoundError"],
        MiddlewareKind.SessionLocation => ["InvalidRequestError", "SessionNotFoundError", "LocationNotFoundError"],
        MiddlewareKind.FormLocation => ["InvalidRequestError", "SessionNotFoundError", "LocationNotFoundError"],
        _ => [],
    };

    public static string ServiceKey(MiddlewareKind kind) => kind switch
    {
        MiddlewareKind.Authorization => "@opencode/HttpApiAuthorization",
        MiddlewareKind.SchemaError => "@opencode/HttpApiSchemaError",
        MiddlewareKind.Location => "@opencode/client/LocationMiddleware",
        MiddlewareKind.SessionLocation => "@opencode/client/SessionLocationMiddleware",
        MiddlewareKind.FormLocation => "@opencode/client/FormLocationMiddleware",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
