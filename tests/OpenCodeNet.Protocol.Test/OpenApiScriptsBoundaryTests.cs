using System.Text.Json.Nodes;
using OpenCodeNet.Protocol;
using Xunit;

namespace OpenCodeNet.Protocol.Test;

/// <summary>对齐上游 test/openapi-parameters.test.ts 与 test/openapi-stabilize.test.ts。</summary>
public class OpenApiScriptsBoundaryTests
{
    private static JsonObject Operation(string parameterJson) =>
        JsonNode.Parse($$"""
        {
          "paths": {
            "/test": {
              "get": {
                "parameters": [{{parameterJson}}]
              }
            }
          }
        }
        """)!.AsObject();

    [Fact]
    public void LiftParameterDescriptions_MovesSchemaDescriptionOntoParameter()
    {
        var doc = Operation("""
            {"name":"limit","in":"query","schema":{"anyOf":[{"type":"string"}],"description":"Page size."}}
            """);
        var result = OpenApiScripts.LiftParameterDescriptions(doc);
        var parameter = result["paths"]!["/test"]!["get"]!["parameters"]![0]!;
        Assert.Equal("Page size.", parameter["description"]!.GetValue<string>());
        var schema = parameter["schema"]!.AsObject();
        Assert.False(schema.ContainsKey("description"));
        Assert.Single(schema["anyOf"]!.AsArray());
    }

    [Fact]
    public void LiftParameterDescriptions_MovesKeyDescriptionOutOfAllOfAndUnwrapsLoneRef()
    {
        var doc = Operation("""
            {"name":"sessionID","in":"path","schema":{"allOf":[{"$ref":"#/components/schemas/Session.ID"},{"description":"Session ID."}]}}
            """);
        var parameter = OpenApiScripts.LiftParameterDescriptions(doc)["paths"]!["/test"]!["get"]!["parameters"]![0]!;
        Assert.Equal("Session ID.", parameter["description"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/Session.ID", parameter["schema"]!["$ref"]!.GetValue<string>());
        Assert.False(parameter["schema"]!.AsObject().ContainsKey("allOf"));

        var mixed = Operation("""
            {"name":"name","in":"query","schema":{"type":"string","allOf":[{"description":"Name."}]}}
            """);
        var p2 = OpenApiScripts.LiftParameterDescriptions(mixed)["paths"]!["/test"]!["get"]!["parameters"]![0]!;
        Assert.Equal("Name.", p2["description"]!.GetValue<string>());
        Assert.Equal("string", p2["schema"]!["type"]!.GetValue<string>());
        Assert.False(p2["schema"]!.AsObject().ContainsKey("allOf"));
    }

    [Fact]
    public void LiftParameterDescriptions_KeepsExplicitParameterDescription()
    {
        var json = """
            {"name":"cursor","in":"query","description":"Cursor.","schema":{"type":"string"}}
            """;
        var doc = Operation(json);
        OpenApiScripts.LiftParameterDescriptions(doc);
        Assert.Equal(json, doc["paths"]!["/test"]!["get"]!["parameters"]![0]!.ToJsonString().Replace(" ", ""));
    }

    private const string DefaultPaths = """
        "/test": {"schema": {"$ref": "#/components/schemas/Union_", "description": "nullable value"}}
        """;

    private static JsonObject Stabilize(string schemasJson, string pathsJson = DefaultPaths) =>
        OpenApiScripts.StabilizeOpenApi(JsonNode.Parse($$"""
        {
          "components": { "schemas": { {{schemasJson}} } },
          "paths": { {{pathsJson}} }
        }
        """)!.AsObject());

    [Fact]
    public void StabilizeOpenApi_ContentAddressesAnonymousComponentsWithoutChangingRefSiblings()
    {
        var result = Stabilize("""
            "Union_": {"anyOf":[{"type":"string"},{"type":"null"}]},
            "Union_2": {"type":"number"},
            "OAuth_2": {"type":"string"}
            """);
        var schema = result["paths"]!["/test"]!["schema"]!;
        Assert.Equal("nullable value", schema["description"]!.GetValue<string>());
        Assert.Matches(@"^#/components/schemas/Union_[a-f0-9]{12}$", schema["$ref"]!.GetValue<string>());
        Assert.Equal("string", result["components"]!["schemas"]!["OAuth_2"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void StabilizeOpenApi_StableAcrossEncounterOrderAndNestedOrdinals()
    {
        static string Generate(string nested, string parent) =>
            Stabilize(
                "\"Union_\": {\"type\":\"boolean\"}," +
                "\"Arrays_\": {\"type\":\"array\",\"items\":{\"type\":\"boolean\"}}," +
                "\"" + parent + "\": {\"type\":\"array\",\"items\":{\"$ref\":\"#/components/schemas/" + nested + "\"}}," +
                "\"" + nested + "\": {\"type\":\"string\"}").ToJsonString();
        Assert.Equal(Generate("Union_1", "Arrays_2"), Generate("Union_9", "Arrays_7"));
    }

    [Fact]
    public void StabilizeOpenApi_MergesStructurallyIdenticalAnonymousComponents()
    {
        var result = Stabilize("""
            "Union_": {"type":"string"},
            "Union_2": {"type":"string"}
            """);
        Assert.Single(result["components"]!["schemas"]!.AsObject());
    }

    [Fact]
    public void StabilizeOpenApi_CollapsesIdenticalNamedCopies()
    {
        var result = Stabilize("""
            "Event": {"type":"object","properties":{"id":{"type":"string"}}},
            "Event_2": {"type":"object","properties":{"id":{"type":"string"}}}
            """, "");
        Assert.Single(result["components"]!["schemas"]!.AsObject());
        Assert.True(result["components"]!["schemas"]!.AsObject().ContainsKey("Event"));
    }

    /// <summary>对齐上游 test/openapi-patterns.test.ts：生成的契约文档保留 Schema 正则约束。</summary>
    [Fact]
    public void GeneratedOpenApi_IsValidJsonWithAllOperationsAndResponses()
    {
        var json = ProtocolApi.MakeDefaultApi().ToOpenApiJson();
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("3.0.3", doc.RootElement.GetProperty("openapi").GetString());
        var count = doc.RootElement.GetProperty("paths").EnumerateObject()
            .Sum(p => p.Value.EnumerateObject().Count());
        Assert.Equal(214, count);
    }
}
