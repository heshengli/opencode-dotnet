using System.Diagnostics;
using System.Text.Json;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public sealed class ValidatorConsistencyTests
{
    private sealed record FixtureCase(
        string Name,
        string Validator,
        string Type,
        int Version,
        JsonElement Payload,
        bool Valid,
        IReadOnlyList<string> Missing);

    private sealed record Fixture(IReadOnlyList<FixtureCase> Cases);

    private sealed record Result(string Name, bool Valid, IReadOnlyList<string> Missing);

    [Fact]
    public async Task CSharpTypeScriptAndPythonValidatorsAgree()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var schema = EventSchemaGenerator.Load(Path.Combine(repoRoot, "schemas", "run-events.json"));
        var fixture = JsonSerializer.Deserialize<Fixture>(
            File.ReadAllText(Path.Combine(repoRoot, "schemas", "fixtures", "validator-cases.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        using var ws = new TempDir();
        var tsPath = Path.Combine(ws.Root, "events.ts");
        var pyPath = Path.Combine(ws.Root, "events.py");
        await File.WriteAllTextAsync(tsPath, EventSchemaGenerator.GenerateTypescript(schema));
        await File.WriteAllTextAsync(pyPath, EventSchemaGenerator.GeneratePython(schema));

        var jsDir = Path.Combine(ws.Root, "js");
        Directory.CreateDirectory(jsDir);
        await RunAsync(await ResolveToolAsync("tsc.CMD"), "--target", "ES2020", "--module", "commonjs", "--outDir", jsDir, tsPath);

        var jsRunner = Path.Combine(ws.Root, "run.js");
        await File.WriteAllTextAsync(jsRunner, $$"""
            const fs = require('fs');
            const path = require('path');
            const mod = require({{JsonSerializer.Serialize(Path.Combine(jsDir, "events.js"))}});
            const cases = JSON.parse(fs.readFileSync({{JsonSerializer.Serialize(Path.Combine(repoRoot, "schemas", "fixtures", "validator-cases.json"))}}, 'utf8'));
            const out = cases.cases.map(c => {
              const errors = mod['validate' + c.validator](c.payload);
              return { name: c.name, valid: errors.length === 0, missing: errors.map(e => e.split(':')[0]) };
            });
            console.log(JSON.stringify(out));
            """);

        var pyRunner = Path.Combine(ws.Root, "run.py");
        await File.WriteAllTextAsync(pyRunner, $$"""
            import importlib.util, json, re, sys
            spec = importlib.util.spec_from_file_location("events", {{JsonSerializer.Serialize(pyPath).Replace('"', '\'')}})
            mod = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(mod)
            with open({{JsonSerializer.Serialize(Path.Combine(repoRoot, "schemas", "fixtures", "validator-cases.json")).Replace('"', '\'')}}, encoding="utf-8") as f:
                cases = json.load(f)["cases"]
            out = []
            for c in cases:
                name = "validate_" + re.sub(r'(?<!^)(?=[A-Z])', '_', c["validator"]).lower()
                errors = getattr(mod, name)(c["payload"])
                out.append({"name": c["name"], "valid": len(errors) == 0, "missing": [e.split(":")[0] for e in errors]})
            print(json.dumps(out))
            """);

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var tsResults = JsonSerializer.Deserialize<List<Result>>(await RunAsync(await ResolveToolAsync("node"), jsRunner), options)!;
        var pyResults = JsonSerializer.Deserialize<List<Result>>(await RunAsync(await ResolveToolAsync("python"), pyRunner), options)!;

        Assert.Equal(fixture.Cases.Count, tsResults.Count);
        Assert.Equal(fixture.Cases.Count, pyResults.Count);

        foreach (var testCase in fixture.Cases)
        {
            var validation = EventSchemaRegistry.Validate(new RunEventRecord(
                1,
                testCase.Name,
                testCase.Type,
                testCase.Version,
                testCase.Payload.GetRawText(),
                DateTimeOffset.UtcNow), upcast: false);

            var cs = new Result(testCase.Name, validation.IsValid, MissingFields(validation.Errors).ToList());
            var ts = tsResults.Single(r => r.Name == testCase.Name);
            var py = pyResults.Single(r => r.Name == testCase.Name);

            Assert.Equal(testCase.Valid, cs.Valid);
            Assert.Equal(testCase.Missing, cs.Missing);
            Assert.Equal(cs.Valid, ts.Valid);
            Assert.Equal(cs.Missing, ts.Missing);
            Assert.Equal(cs.Valid, py.Valid);
            Assert.Equal(cs.Missing, py.Missing);
        }
    }

    private static IEnumerable<string> MissingFields(IEnumerable<string> errors) =>
        errors.Select(e =>
        {
            var index = e.IndexOf(':');
            return (index >= 0 ? e[(index + 1)..] : e).Trim();
        });

    private static async Task<string> ResolveToolAsync(string name)
    {
        try
        {
            var output = await RunRawAsync("cmd.exe", "/c", "where", name);
            var path = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            return string.IsNullOrWhiteSpace(path) ? name : path;
        }
        catch
        {
            return name;
        }
    }

    private static async Task<string> RunAsync(string fileName, params string[] arguments) =>
        await RunRawAsync(fileName, arguments);

    private static async Task<string> RunRawAsync(string fileName, params string[] arguments)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Cannot start {fileName}");
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{fileName} failed: {stderr}");
        return stdout.Trim();
    }
}
