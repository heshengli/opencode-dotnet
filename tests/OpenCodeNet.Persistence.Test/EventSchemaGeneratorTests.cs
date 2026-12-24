using System.Text.Json;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public sealed class EventSchemaGeneratorTests
{
    [Fact]
    public async Task Generate_ProducesConstantsAndUpcasterSkeleton()
    {
        using var ws = new TempDir();
        var schemaPath = Path.Combine(ws.Root, "run-events.json");
        await File.WriteAllTextAsync(schemaPath, """
        {
          "namespace": "Demo.Generated",
          "events": [
            {
              "type": "run.claimed",
              "version": 1,
              "description": "legacy",
              "requiredFields": [],
              "upcastToVersion": 2,
              "upcastDefaults": { "ownerId": "legacy-v1", "leaseUntil": null }
            }
          ]
        }
        """);

        var code = EventSchemaGenerator.Generate(EventSchemaGenerator.Load(schemaPath));

        Assert.Contains("namespace Demo.Generated;", code);
        Assert.Contains("RunClaimedV1Type", code);
        Assert.Contains("public const int RunClaimedV1 = 1;", code);
        Assert.Contains("payload[\"ownerId\"] = \"legacy-v1\";", code);
        Assert.Contains("payload[\"leaseUntil\"] = null;", code);
        Assert.Contains("ValidateRunClaimedV1", code);
    }

    [Fact]
    public async Task Generate_ProducesDtosAndValidators()
    {
        using var ws = new TempDir();
        var schemaPath = Path.Combine(ws.Root, "run-events.json");
        await File.WriteAllTextAsync(schemaPath, """
        {
          "namespace": "Demo.Generated",
          "events": [
            {
              "type": "run.claimed",
              "version": 2,
              "description": "current",
              "requiredFields": ["ownerId"],
              "fields": [{ "name": "ownerId", "type": "string", "required": true }]
            }
          ]
        }
        """);

        var code = EventSchemaGenerator.Generate(EventSchemaGenerator.Load(schemaPath));

        Assert.Contains("public sealed record RunClaimedV2Payload", code);
        Assert.Contains("JsonPropertyName(\"ownerId\")", code);
        Assert.Contains("ValidateRunClaimedV2", code);
    }

    [Fact]
    public async Task GenerateMultiLanguage_ProducesTypeScriptAndPython()
    {
        using var ws = new TempDir();
        var schemaPath = Path.Combine(ws.Root, "run-events.json");
        await File.WriteAllTextAsync(schemaPath, """
        {
          "namespace": "Demo.Generated",
          "events": [
            {
              "type": "run.claimed",
              "version": 2,
              "description": "current",
              "requiredFields": ["ownerId"],
              "fields": [{ "name": "ownerId", "type": "string", "required": true }]
            }
          ]
        }
        """);
        var schema = EventSchemaGenerator.Load(schemaPath);

        var ts = EventSchemaGenerator.GenerateTypescript(schema);
        var py = EventSchemaGenerator.GeneratePython(schema);

        Assert.Contains("export interface RunClaimedV2Payload", ts);
        Assert.Contains("export function validateRunClaimedV2", ts);
        Assert.Contains("class RunClaimedV2Payload", py);
        Assert.Contains("def validate_run_claimed_v2", py);
    }

    [Fact]
    public void Load_ThrowsForInvalidJson()
    {
        using var ws = new TempDir();
        var path = Path.Combine(ws.Root, "bad.json");
        File.WriteAllText(path, "not json");

        Assert.Throws<JsonException>(() => EventSchemaGenerator.Load(path));
    }
}
