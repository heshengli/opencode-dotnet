using System.Net.Http.Headers;
using System.Text.Json;

namespace OpenCodeNet.Core.Providers;

public sealed record UsageLimitModelSpent(string ProviderId, string ModelId, string Name, double? Spent);

public sealed record UsageLimitBudget(
    string Id,
    double Limit,
    double Spent,
    string Scope,
    string Per,
    string Coverage,
    IReadOnlyList<UsageLimitModelSpent> Models,
    IReadOnlyList<string> Vendors,
    double? InputPriceAtLeast,
    bool Picked,
    bool Shared,
    long ResetsAt);

public sealed record UsageLimitGoMeter(double Percent, bool Limited, long ResetsAt);

public sealed record UsageLimitGo(
    UsageLimitGoMeter Rolling, UsageLimitGoMeter Weekly, UsageLimitGoMeter Monthly);

public sealed record UsageLimitsWorkspace(string Id, string? Name, string UsageUrl);

public sealed record UsageLimitsInfo(
    UsageLimitsWorkspace Workspace,
    UsageLimitGo? Go,
    IReadOnlyList<UsageLimitBudget> Budgets);

public sealed class UsageLimitsUnavailableException(string message) : Exception(message);

/// <summary>
/// OpenCode Console 用量与预算读取。
/// 对齐 packages/core/src/usage-limits.ts：GET /api/policies/current-budgets 与
/// GET {origin}/zen/go/v1/usage 并发读取、403 视为无额度、15 秒超时。
/// </summary>
public sealed class UsageLimitsService
{
    public const string DefaultServer = "https://opencode.ai";

    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;

    public UsageLimitsService(HttpClient? http = null, TimeSpan? timeout = null)
    {
        _http = http ?? new HttpClient();
        _timeout = timeout ?? TimeSpan.FromSeconds(15);
    }

    public async Task<UsageLimitsInfo?> GetAsync(
        string token, string workspaceId, string? orgName = null,
        string? server = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(workspaceId)) return null;
        var root = (server ?? DefaultServer).TrimEnd('/');
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        try
        {
            var budgetsTask = ReadBudgetsAsync(root, token, cts.Token);
            var goTask = ReadGoAsync(root, token, workspaceId, cts.Token);
            await Task.WhenAll(budgetsTask, goTask);
            return new UsageLimitsInfo(
                new UsageLimitsWorkspace(workspaceId, orgName, $"{root}/{workspaceId}/activity/overview"),
                await goTask,
                await budgetsTask);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UsageLimitsUnavailableException("OpenCode Console usage limits timed out");
        }
        catch (Exception ex) when (ex is not UsageLimitsUnavailableException)
        {
            throw new UsageLimitsUnavailableException("OpenCode Console usage limits are unavailable: " + ex.Message);
        }
    }

    public async Task<IReadOnlyList<UsageLimitBudget>> ReadBudgetsAsync(
        string server, string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, server.TrimEnd('/') + "/api/policies/current-budgets");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden) return [];
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var result = new List<UsageLimitBudget>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var models = new List<UsageLimitModelSpent>();
            if (item.TryGetProperty("models", out var ms) && ms.ValueKind == JsonValueKind.Array)
                foreach (var m in ms.EnumerateArray())
                    models.Add(new UsageLimitModelSpent(
                        JsonHelper.S(m, "providerID") ?? "", JsonHelper.S(m, "modelID") ?? "",
                        JsonHelper.S(m, "name") ?? "", JsonHelper.D(m, "spentDollars")));
            var vendors = new List<string>();
            if (item.TryGetProperty("vendors", out var vs) && vs.ValueKind == JsonValueKind.Array)
                vendors.AddRange(vs.EnumerateArray()
                    .Where(v => v.ValueKind == JsonValueKind.Object)
                    .Select(v => JsonHelper.S(v, "name") ?? "").Where(n => n.Length > 0));
            result.Add(new UsageLimitBudget(
                JsonHelper.S(item, "ruleID") ?? "",
                JsonHelper.D(item, "limitDollars") ?? 0,
                JsonHelper.D(item, "spentDollars") ?? 0,
                JsonHelper.S(item, "scope") ?? "",
                JsonHelper.S(item, "per") ?? "",
                JsonHelper.S(item, "coverage") ?? "",
                models, vendors,
                JsonHelper.D(item, "inputPriceAtLeast"),
                JsonHelper.B(item, "picked") ?? false,
                JsonHelper.B(item, "shared") ?? false,
                ParseEpochMs(item, "resetsAt")));
        }
        return result;
    }

    public async Task<UsageLimitGo?> ReadGoAsync(
        string server, string token, string workspaceId, CancellationToken ct = default)
    {
        var origin = new Uri(server.TrimEnd('/')).GetLeftPart(UriPartial.Authority);
        using var req = new HttpRequestMessage(HttpMethod.Get, origin + "/zen/go/v1/usage");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("x-opencode-org-id", workspaceId);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden) return null;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var usage = JsonHelper.Prop(doc.RootElement, "usage");
        if (usage.ValueKind != JsonValueKind.Object) return null;
        return new UsageLimitGo(
            Meter(JsonHelper.Prop(usage, "rolling")),
            Meter(JsonHelper.Prop(usage, "weekly")),
            Meter(JsonHelper.Prop(usage, "monthly")));
    }

    private static UsageLimitGoMeter Meter(JsonElement e) => new(
        JsonHelper.D(e, "percent") ?? 0,
        JsonHelper.S(e, "status") == "rate-limited",
        ParseEpochMs(e, "resetsAt"));

    private static long ParseEpochMs(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(v.GetString(), out var dt))
            return dt.ToUnixTimeMilliseconds();
        return 0;
    }
}
