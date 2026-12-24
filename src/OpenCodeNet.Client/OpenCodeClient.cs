using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Config;
using OpenCodeNet.Core.Services;
using OpenCodeNet.Core.Sessions;

namespace OpenCodeNet.Client;

public sealed record ServerInfo(string Name, string Version, int ProtocolVersion, string Workspace);
public sealed record PathInfo(string Workspace, string Config, string AgentsMd, string Sessions);
public sealed record PromptResult(string FinalText, int Steps, bool HitMaxSteps, bool Failed, TokenUsage TotalUsage);

/// <summary>
/// OpenCodeNet.Client：从同一份服务端契约生成的轻量 SDK（手写版）。
/// 命名空间对齐 OpenCode client.ts 的 server/agent/model/session/event/config/debug。
/// </summary>
public sealed class OpenCodeClient
{
    private readonly HttpClient _http;

    public OpenCodeClient(string baseUrl, HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
        if (_http.BaseAddress is null)
            _http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");

        Server = new ServerApi(_http);
        Agent = new AgentApi(_http);
        Model = new ModelApi(_http);
        Session = new SessionApi(_http);
        Event = new EventApi(_http);
        Config = new ConfigApi(_http);
        Debug = new DebugApi(_http);
        CodeMode = new CodeModeApi(_http);
        Generate = new GenerateApi(_http);
    }

    public ServerApi Server { get; }
    public AgentApi Agent { get; }
    public ModelApi Model { get; }
    public SessionApi Session { get; }
    public EventApi Event { get; }
    public ConfigApi Config { get; }
    public DebugApi Debug { get; }
    public CodeModeApi CodeMode { get; }
    public GenerateApi Generate { get; }
}

public abstract class ApiBase(HttpClient http)
{
    protected readonly HttpClient Http = http;
    protected static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    protected async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken = default)
    {
        var response = await Http.GetAsync(path, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(JsonOpts, cancellationToken)
            ?? throw new JsonException($"Empty response from {path}");
    }
}

public sealed class ServerApi(HttpClient http) : ApiBase(http)
{
    public Task<ServerInfo> GetInfoAsync(CancellationToken cancellationToken = default) =>
        GetAsync<ServerInfo>("api/info", cancellationToken);
}

public sealed class AgentApi(HttpClient http) : ApiBase(http)
{
    public Task<IReadOnlyList<AgentInfo>> ListAsync(CancellationToken cancellationToken = default) =>
        GetAsync<IReadOnlyList<AgentInfo>>("api/agent", cancellationToken);

    public Task<AgentInfo> GetAsync(string name, CancellationToken cancellationToken = default) =>
        GetAsync<AgentInfo>($"api/agent/{Uri.EscapeDataString(name)}", cancellationToken);
}

public sealed class ModelApi(HttpClient http) : ApiBase(http)
{
    public Task<IReadOnlyList<ModelInfo>> ListAsync(string? provider = null, CancellationToken cancellationToken = default)
    {
        var query = string.IsNullOrWhiteSpace(provider) ? "" : $"?provider={Uri.EscapeDataString(provider)}";
        return GetAsync<IReadOnlyList<ModelInfo>>("api/model" + query, cancellationToken);
    }

    public Task<ModelInfo> GetAsync(string id, CancellationToken cancellationToken = default) =>
        GetAsync<ModelInfo>($"api/model/{Uri.EscapeDataString(id)}", cancellationToken);
}

public sealed class SessionApi(HttpClient http) : ApiBase(http)
{
    public Task<IReadOnlyList<SessionSummary>> ListAsync(int? take = null, CancellationToken cancellationToken = default)
    {
        var query = take is null ? "" : $"?take={take}";
        return GetAsync<IReadOnlyList<SessionSummary>>("api/session" + query, cancellationToken);
    }

    public Task<SessionStats> StatsAsync(CancellationToken cancellationToken = default) =>
        GetAsync<SessionStats>("api/session/stats", cancellationToken);

    public Task<Session> GetAsync(string id, CancellationToken cancellationToken = default) =>
        GetAsync<Session>($"api/session/{Uri.EscapeDataString(id)}", cancellationToken);

    public async Task<Session> CreateAsync(string? agent = null, string? model = null, CancellationToken cancellationToken = default)
    {
        var response = await Http.PostAsJsonAsync("api/session", new { agent, model }, JsonOpts, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Session>(JsonOpts, cancellationToken)
            ?? throw new JsonException("Empty create response");
    }

    public async Task<PromptResult> PromptAsync(string id, string text, string? agent = null, CancellationToken cancellationToken = default)
    {
        var response = await Http.PostAsJsonAsync(
            $"api/session/{Uri.EscapeDataString(id)}/prompt",
            new { text, agent },
            JsonOpts,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PromptResult>(JsonOpts, cancellationToken)
            ?? throw new JsonException("Empty prompt response");
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        var response = await Http.DeleteAsync($"api/session/{Uri.EscapeDataString(id)}", cancellationToken);
        return response.IsSuccessStatusCode;
    }

    public async Task<string> ExportAsync(string id, CancellationToken cancellationToken = default)
    {
        var response = await Http.GetAsync($"api/session/{Uri.EscapeDataString(id)}/export", cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    public async Task<Session> ImportAsync(string json, CancellationToken cancellationToken = default)
    {
        var response = await Http.PostAsJsonAsync("api/session/import", new { json }, JsonOpts, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Session>(JsonOpts, cancellationToken)
            ?? throw new JsonException("Empty import response");
    }
}

public sealed class ConfigApi(HttpClient http) : ApiBase(http)
{
    public Task<OpenCodeNetConfig> GetAsync(CancellationToken cancellationToken = default) =>
        GetAsync<OpenCodeNetConfig>("api/config", cancellationToken);
}

public sealed class DebugApi(HttpClient http) : ApiBase(http)
{
    public Task<PathInfo> PathsAsync(CancellationToken cancellationToken = default) =>
        GetAsync<PathInfo>("api/debug/paths", cancellationToken);

    public Task<JsonElement> DbStatusAsync(CancellationToken cancellationToken = default) =>
        GetAsync<JsonElement>("api/debug/db", cancellationToken);

    public async Task<string> DbSchemaAsync(CancellationToken cancellationToken = default)
    {
        var response = await Http.GetAsync("api/debug/db/schema", cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    public async Task<JsonElement> DbImportAsync(CancellationToken cancellationToken = default)
    {
        var response = await Http.PostAsync("api/debug/db/import", null, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(JsonOpts, cancellationToken);
    }
}

public sealed class CodeModeApi(HttpClient http) : ApiBase(http)
{
    public Task<JsonElement> CatalogAsync(CancellationToken cancellationToken = default) =>
        GetAsync<JsonElement>("api/codemode/catalog", cancellationToken);

    public Task<JsonElement> InstructionsAsync(CancellationToken cancellationToken = default) =>
        GetAsync<JsonElement>("api/codemode/instructions", cancellationToken);

    public async Task<JsonElement> ExecuteAsync(
        string code, string? runId = null, int? timeout = null, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?> { ["code"] = code };
        if (runId is not null) payload["runId"] = runId;
        if (timeout is not null) payload["timeout"] = timeout;
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await Http.PostAsync("api/codemode/execute", content, cancellationToken);
        return await response.Content.ReadFromJsonAsync<JsonElement>(JsonOpts, cancellationToken);
    }

    public async Task<JsonElement> SuspendAsync(
        string code, string? sessionId = null, string? runId = null,
        int? delayMs = null, int? maxBytes = null, long? visibleSeq = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?> { ["code"] = code };
        if (sessionId is not null) payload["sessionId"] = sessionId;
        if (runId is not null) payload["runId"] = runId;
        if (delayMs is not null) payload["delayMs"] = delayMs;
        if (maxBytes is not null) payload["maxBytes"] = maxBytes;
        if (visibleSeq is not null) payload["visibleSeq"] = visibleSeq;
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await Http.PostAsync("api/codemode/suspend", content, cancellationToken);
        return await response.Content.ReadFromJsonAsync<JsonElement>(JsonOpts, cancellationToken);
    }

    public async Task<JsonElement> ResumeAsync(
        string? sessionId = null, JsonElement? snapshot = null, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?>();
        if (sessionId is not null) payload["sessionId"] = sessionId;
        if (snapshot is JsonElement snap) payload["snapshot"] = snap;
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await Http.PostAsync("api/codemode/resume", content, cancellationToken);
        return await response.Content.ReadFromJsonAsync<JsonElement>(JsonOpts, cancellationToken);
    }

    public Task<JsonElement> SnapshotsAsync(CancellationToken cancellationToken = default) =>
        GetAsync<JsonElement>("api/codemode/snapshots", cancellationToken);
}

public sealed class GenerateApi(HttpClient http) : ApiBase(http)
{
    public Task<JsonElement> ModelsAsync(string? kind = null, CancellationToken cancellationToken = default) =>
        GetAsync<JsonElement>("api/generate/models" + (kind is null ? "" : "?kind=" + Uri.EscapeDataString(kind)), cancellationToken);

    public Task<JsonElement> ImageAsync(JsonElement args, CancellationToken cancellationToken = default) =>
        PostAsync("api/generate/image", args, cancellationToken);

    public Task<JsonElement> VideoAsync(JsonElement args, CancellationToken cancellationToken = default) =>
        PostAsync("api/generate/video", args, cancellationToken);

    public Task<JsonElement> JobsAsync(CancellationToken cancellationToken = default) =>
        GetAsync<JsonElement>("api/generate/jobs", cancellationToken);

    public Task<JsonElement> JobAsync(string id, CancellationToken cancellationToken = default) =>
        GetAsync<JsonElement>("api/generate/jobs/" + Uri.EscapeDataString(id), cancellationToken);

    public Task<JsonElement> CancelJobAsync(string id, CancellationToken cancellationToken = default) =>
        PostAsync("api/generate/jobs/" + Uri.EscapeDataString(id) + "/cancel", JsonDocument.Parse("{}").RootElement, cancellationToken);

    private async Task<JsonElement> PostAsync(string path, JsonElement payload, CancellationToken ct)
    {
        using var content = new StringContent(payload.GetRawText(), Encoding.UTF8, "application/json");
        var response = await Http.PostAsync(path, content, ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(JsonOpts, ct);
    }
}

public sealed class EventApi(HttpClient http)
{
    /// <summary>订阅单条 SSE 流；yield 的是 JSON 字符串，便于调用方按 EventEnvelope 解析。</summary>
    public async IAsyncEnumerable<string> SubscribeAsync(
        IReadOnlyList<string>? types = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var query = types is { Count: > 0 } ? "?types=" + string.Join(",", types.Select(Uri.EscapeDataString)) : "";
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/event" + query);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        while (true)
        {
            var line = await reader.ReadLineAsync();
            if (line is null) break;
            if (line.StartsWith("data:", StringComparison.Ordinal))
                yield return line[5..].Trim();
        }
    }
}
