using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Acp;

public static class AcpElicitationMethods
{
    public const string Create = "elicitation/create";
}

public sealed record AcpFormOption(string Value, string Label, string? Description = null);

public sealed record AcpFormWhen(string Key, string Op, object? Value);

/// <summary>OpenCode Form.Field 的 ACP 侧映射（对齐 @opencode/schema/form）。</summary>
public sealed record AcpFormField(
    string Key,
    string Type,
    string? Title = null,
    string? Description = null,
    bool Required = false,
    bool Hidden = false,
    object? Default = null,
    IReadOnlyList<AcpFormOption>? Options = null,
    bool Custom = false,
    string? Format = null,
    int? MinLength = null,
    int? MaxLength = null,
    string? Pattern = null,
    double? Minimum = null,
    double? Maximum = null,
    int? MinItems = null,
    int? MaxItems = null,
    IReadOnlyList<AcpFormWhen>? When = null);

public sealed record AcpFormInfo(
    string Id,
    string SessionId,
    string Title,
    IReadOnlyList<AcpFormField> Fields,
    string? Kind = null,
    string? ToolCallId = null);

/// <summary>
/// ACP 表单 elicitation 桥接：把 OpenCode Form 请求转换为 <c>elicitation/create</c> 请求，
/// 并把客户端响应回填为 Form.Answer 或 "cancel"。
/// 对齐 packages/cli/src/acp/elicitation.ts（含凭据保护、custom 字段、未展示消息）。
/// </summary>
public static class AcpElicitationBridge
{
    public const string QuestionKind = "question";
    public const string UnshownQuestionMessage =
        "The question couldn't be shown to the user in this client. Continue without an answer: " +
        "make reasonable assumptions and state them, or ask the user in your reply if you can't proceed.";

    private static readonly HashSet<string> ElicitedKinds = new(StringComparer.Ordinal)
    {
        QuestionKind, "websearch.provider",
    };

    private static readonly Regex Credential = new(
        "password|passphrase|secret|token|api[_ -]?key|credential|private[_ -]?key",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>把 Form 转成 ACP ElicitationSchema；客户端不支持或存在不可披露字段时返回 null。</summary>
    public static Dictionary<string, object?>? RequestedSchema(AcpFormInfo form, AcpCapabilities capabilities)
    {
        if (!capabilities.FormElicitation) return null;
        if (form.Kind is null || !ElicitedKinds.Contains(form.Kind)) return null;

        var elicited = form.Fields.Select(Elicited).ToArray();
        if (elicited.Any(CollectsSecret)) return null;
        var fields = elicited.Where(f => f.Type != "external").ToArray();
        if (fields.Length != form.Fields.Count || fields.Any(f => f.When?.Count > 0)) return null;
        if (fields.Any(f => f.Hidden && f.Required && f.Default is null)) return null;

        var keys = new HashSet<string>(fields.Select(f => f.Key), StringComparer.Ordinal);
        var visible = fields.Where(f => !f.Hidden).ToArray();
        if (!visible.All(f => Representable(f, keys))) return null;

        var properties = new Dictionary<string, object?>();
        foreach (var field in visible)
            foreach (var (name, schema) in Properties(field))
                properties[name] = schema;

        return new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = visible.Where(f => f.Required).Select(f => f.Key).ToArray(),
        };
    }

    /// <summary>选项可携带自定义输入时，若其措辞像凭据，则只保留选项、不收集 typed answer。</summary>
    private static AcpFormField Elicited(AcpFormField field)
    {
        if (!IsSelect(field) || !field.Custom || !CredentialLike(field)) return field;
        return field with { Custom = false };
    }

    private static bool CollectsSecret(AcpFormField field)
    {
        if (field.Type == "boolean") return false;
        if (IsSelect(field) && !field.Custom) return false;
        return CredentialLike(field);
    }

    private static bool IsSelect(AcpFormField field) =>
        (field.Type == "string" || field.Type == "multiselect") && HasOptions(field);

    private static bool CredentialLike(AcpFormField field)
    {
        var labels = (field.Type == "string" || field.Type == "multiselect")
            ? (field.Options ?? []).Select(o => o.Label)
            : [];
        return new[] { field.Key, field.Title, field.Description }
            .Concat(labels)
            .Any(text => text is not null && Credential.IsMatch(text));
    }

    private static bool HasOptions(AcpFormField field) =>
        field.Type == "multiselect" || field.Options is not null;

    private static bool Representable(AcpFormField field, HashSet<string> keys)
    {
        if (field.Type != "string" && field.Type != "multiselect") return true;
        if (!HasOptions(field)) return true;
        var values = new HashSet<string>((field.Options ?? []).Select(o => o.Value), StringComparer.Ordinal);
        var defaults = field.Default switch
        {
            null => [],
            string s => [s],
            IEnumerable<string> list => list.ToArray(),
            _ => [],
        };
        if (defaults.Any(d => !values.Contains(d))) return false;
        if (!field.Custom) return true;
        if (field.Required || keys.Contains(CustomKey(field))) return false;
        return field.Type == "string" || (field.MinItems is null && field.MaxItems is null);
    }

    private static IEnumerable<(string Key, Dictionary<string, object?> Schema)> Properties(AcpFormField field)
    {
        var baseProps = new Dictionary<string, object?>();
        if (field.Title is not null) baseProps["title"] = field.Title;
        if (field.Description is not null) baseProps["description"] = field.Description;

        switch (field.Type)
        {
            case "string":
            {
                if (!HasOptions(field))
                {
                    var schema = With(baseProps, "type", "string");
                    foreach (var (k, v) in StringConstraints(field)) schema[k] = v;
                    if (field.Default is not null) schema["default"] = field.Default;
                    yield return (field.Key, schema);
                    yield break;
                }
                var select = With(baseProps, "type", "string");
                select["oneOf"] = Options(field);
                if (field.Default is not null) select["default"] = field.Default;
                yield return (field.Key, select);
                if (field.Custom)
                    yield return Other(field, "Type your own answer");
                yield break;
            }
            case "multiselect":
            {
                var select = With(baseProps, "type", "array");
                select["items"] = new Dictionary<string, object?> { ["anyOf"] = Options(field) };
                if (field.Required) select["minItems"] = Math.Max(field.MinItems ?? 0, 1);
                else if (field.MinItems is not null) select["minItems"] = field.MinItems;
                if (field.MaxItems is not null) select["maxItems"] = field.MaxItems;
                if (field.Default is not null) select["default"] = field.Default;
                yield return (field.Key, select);
                if (field.Custom)
                    yield return Other(field, "Add your own answer");
                yield break;
            }
            case "number":
            case "integer":
            {
                var schema = With(baseProps, "type", field.Type);
                if (field.Minimum is not null) schema["minimum"] = field.Minimum;
                if (field.Maximum is not null) schema["maximum"] = field.Maximum;
                if (field.Default is not null) schema["default"] = field.Default;
                yield return (field.Key, schema);
                yield break;
            }
            case "boolean":
            {
                var schema = With(baseProps, "type", "boolean");
                if (field.Default is not null) schema["default"] = field.Default;
                yield return (field.Key, schema);
                yield break;
            }
        }
    }

    private static (string Key, Dictionary<string, object?> Schema) Other(AcpFormField field, string description)
    {
        var schema = new Dictionary<string, object?>
        {
            ["type"] = "string",
            ["title"] = $"{field.Title ?? field.Key} (other)",
            ["description"] = description,
        };
        if (field.Type == "string")
            foreach (var (k, v) in StringConstraints(field)) schema[k] = v;
        return (CustomKey(field), schema);
    }

    private static Dictionary<string, object?> StringConstraints(AcpFormField field)
    {
        var result = new Dictionary<string, object?>();
        if (field.Format is not null) result["format"] = field.Format;
        var min = field.Required ? Math.Max(field.MinLength ?? 0, 1) : field.MinLength;
        if (min is not null) result["minLength"] = min;
        if (field.MaxLength is not null) result["maxLength"] = field.MaxLength;
        if (field.Pattern is not null) result["pattern"] = field.Pattern;
        return result;
    }

    private static object[] Options(AcpFormField field) =>
        (field.Options ?? []).Select(o =>
        {
            var d = new Dictionary<string, object?> { ["const"] = o.Value };
            if (o.Label is not null) d["title"] = o.Label;
            if (o.Description is not null) d["description"] = o.Description;
            return (object)d;
        }).ToArray();

    private static string CustomKey(AcpFormField field) => field.Key + "_custom";

    private static Dictionary<string, object?> With(Dictionary<string, object?> source, string key, object value)
    {
        var copy = new Dictionary<string, object?>(source) { [key] = value };
        return copy;
    }

    /// <summary>发起 elicitation/create 请求并解析响应。</summary>
    public static async Task<IReadOnlyDictionary<string, object?>?> AskAsync(
        IAcpPeer peer,
        AcpFormInfo form,
        Dictionary<string, object?> requestedSchema,
        string clientSessionId,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["mode"] = "form",
            ["sessionId"] = clientSessionId,
            ["message"] = form.Title,
            ["requestedSchema"] = requestedSchema,
        };
        if (form.ToolCallId is not null) payload["toolCallId"] = form.ToolCallId;
        var response = await peer.RequestAsync(AcpElicitationMethods.Create,
            JsonSerializer.SerializeToElement(payload, AcpJson.Opts), ct);
        return Answer(form, response);
    }

    /// <summary>对齐 elicitation.ts 的 answer：仅 action=accept 且内容可解码时返回 Form.Answer。</summary>
    public static IReadOnlyDictionary<string, object?>? Answer(AcpFormInfo form, JsonElement response)
    {
        if (AcpJson.S(response, "action") != "accept") return null;
        if (!response.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object)
            return null;
        var values = new Dictionary<string, object?>();
        foreach (var prop in content.EnumerateObject())
        {
            values[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when prop.Value.TryGetDouble(out var d) => d,
                JsonValueKind.Array => prop.Value.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray(),
                _ => null,
            };
        }
        var answer = new Dictionary<string, object?>();
        foreach (var field in form.Fields)
        {
            var value = FieldAnswer(field, values);
            if (value is not null) answer[field.Key] = value;
        }
        return answer;
    }

    private static object? FieldAnswer(AcpFormField field, IReadOnlyDictionary<string, object?> content)
    {
        if (field.Type != "external" && field.Hidden) return field.Default;
        content.TryGetValue(field.Key, out var value);
        if ((field.Type != "string" && field.Type != "multiselect") || !field.Custom || !HasOptions(field))
            return value;
        if (content.TryGetValue(CustomKey(field), out var custom) && custom is string s && s.Trim().Length > 0)
            return field.Type == "string" ? s : value is string[] arr ? (object)arr.Append(s).ToArray() : (object)new[] { s };
        return value;
    }

    /// <summary>从 JSON 解码 Form.Info（供 CLI/Server/测试构造请求）。</summary>
    public static AcpFormInfo DecodeForm(JsonElement element, string? toolCallId = null)
    {
        var id = AcpJson.S(element, "id") ?? "";
        var sessionId = AcpJson.S(element, "sessionID") ?? AcpJson.S(element, "sessionId") ?? "";
        var title = AcpJson.S(element, "title") ?? "";
        var metadata = AcpJson.Prop(element, "metadata");
        var kind = AcpJson.S(metadata, "kind");
        var source = metadata.TryGetProperty("tool", out var t) ? AcpJson.S(t, "id") : null;
        var fields = new List<AcpFormField>();
        if (element.TryGetProperty("fields", out var fs) && fs.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in fs.EnumerateArray())
            {
                var options = new List<AcpFormOption>();
                if (f.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                    foreach (var o in opts.EnumerateArray())
                        options.Add(new AcpFormOption(AcpJson.S(o, "value") ?? "",
                            AcpJson.S(o, "label") ?? "", AcpJson.S(o, "description")));
                var when = new List<AcpFormWhen>();
                if (f.TryGetProperty("when", out var ws) && ws.ValueKind == JsonValueKind.Array)
                    foreach (var w in ws.EnumerateArray())
                        when.Add(new AcpFormWhen(AcpJson.S(w, "key") ?? "", AcpJson.S(w, "op") ?? "eq", null));
                fields.Add(new AcpFormField(
                    AcpJson.S(f, "key") ?? "",
                    AcpJson.S(f, "type") ?? "string",
                    AcpJson.S(f, "title"),
                    AcpJson.S(f, "description"),
                    B(f, "required", false),
                    B(f, "hidden", false),
                    DecodeDefault(AcpJson.Prop(f, "default")),
                    options.Count > 0 ? options : null,
                    B(f, "custom", false),
                    AcpJson.S(f, "format"),
                    I(f, "minLength"), I(f, "maxLength"), AcpJson.S(f, "pattern"),
                    D(f, "minimum"), D(f, "maximum"), I(f, "minItems"), I(f, "maxItems"),
                    when.Count > 0 ? when : null));
            }
        }
        return new AcpFormInfo(id, sessionId, title, fields, kind, toolCallId ?? source);
    }

    private static object? DecodeDefault(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when e.TryGetDouble(out var d) => d,
        JsonValueKind.Array => e.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString()!).ToArray(),
        _ => null,
    };

    private static bool B(JsonElement e, string name, bool fallback) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
        (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : fallback;

    private static int? I(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i)
            ? i : null;

    private static double? D(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetDouble(out var d)
            ? d : null;
}
