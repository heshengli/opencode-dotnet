using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenCodeNet.Plugin;

/// <summary>
/// Port of packages/plugin/src/message.ts: hooks show provider metadata as `providerMetadata`,
/// the name plugins have always used, while model messages carry `native`.
/// </summary>
public static class PluginMessage
{
    public const string ProviderMetadataKey = "providerMetadata";
    public const string NativeKey = "native";
    public const string ContentKey = "content";

    /// <summary>
    /// Project a model message and every part of its `content` array into the shape hooks see:
    /// when `native` is present, expose its value under `providerMetadata` as well (and keep `native`
    /// as the new name a plugin may set to replace `providerMetadata`).
    /// </summary>
    public static JsonNode? Project(JsonNode? node)
    {
        if (node is not JsonObject obj) return node?.DeepClone();
        var result = (JsonObject)obj.DeepClone();
        if (result.TryGetPropertyValue(NativeKey, out var native) && native is not null)
        {
            result[ProviderMetadataKey] = native.DeepClone();
        }
        if (result.TryGetPropertyValue(ContentKey, out var content) && content is JsonArray parts)
        {
            for (var i = 0; i < parts.Count; i++) parts[i] = Project(parts[i]);
        }
        return result;
    }

    public static JsonElement Project(JsonElement element) =>
        JsonSerializer.SerializeToElement(Project(JsonSerializer.Deserialize<JsonNode>(element.GetRawText())));
}
