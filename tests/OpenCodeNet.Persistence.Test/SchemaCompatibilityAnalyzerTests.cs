using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public sealed class SchemaCompatibilityAnalyzerTests
{
    [Fact]
    public void IdenticalSchemas_AreCompatible()
    {
        var schema = EventSchemaGenerator.Load(SchemaPath("""
        {
          "namespace": "Demo",
          "events": [
            { "type": "run.claimed", "version": 2, "description": "x", "requiredFields": ["ownerId"],
              "fields": [{ "name": "ownerId", "type": "string", "required": true }] }
          ]
        }
        """));

        var report = SchemaCompatibilityAnalyzer.Compare(schema, schema);

        Assert.True(report.IsCompatible);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public void DetectsBreakingChanges()
    {
        var baseline = EventSchemaGenerator.Load(SchemaPath("""
        {
          "namespace": "Demo",
          "events": [
            { "type": "run.claimed", "version": 2, "description": "x", "requiredFields": ["ownerId"],
              "fields": [{ "name": "ownerId", "type": "string", "required": true }] }
          ]
        }
        """));
        var candidate = EventSchemaGenerator.Load(SchemaPath("""
        {
          "namespace": "Demo",
          "events": [
            { "type": "run.claimed", "version": 2, "description": "x", "requiredFields": ["ownerId", "leaseUntil"],
              "fields": [
                { "name": "ownerId", "type": "long", "required": true },
                { "name": "leaseUntil", "type": "long", "required": true }
              ] }
          ]
        }
        """));

        var report = SchemaCompatibilityAnalyzer.Compare(baseline, candidate);

        Assert.False(report.IsCompatible);
        Assert.Contains(report.Issues, i => i.Code == "REQUIRED_FIELD_ADDED");
        Assert.Contains(report.Issues, i => i.Code == "FIELD_TYPE_CHANGED");
    }

    [Fact]
    public void DetectsRemovedEvent()
    {
        var baseline = EventSchemaGenerator.Load(SchemaPath("""
        {
          "namespace": "Demo",
          "events": [
            { "type": "run.enqueued", "version": 1, "description": "x", "requiredFields": [] }
          ]
        }
        """));
        var candidate = EventSchemaGenerator.Load(SchemaPath("""
        { "namespace": "Demo", "events": [] }
        """));

        var report = SchemaCompatibilityAnalyzer.Compare(baseline, candidate);

        Assert.False(report.IsCompatible);
        Assert.Contains(report.Issues, i => i.Code == "EVENT_REMOVED");
    }

    private static string SchemaPath(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), $"schema-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return path;
    }
}
