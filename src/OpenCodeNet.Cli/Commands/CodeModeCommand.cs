using System.Text.Json;
using OpenCodeNet.Core.Codemode;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Cli.Commands;

/// <summary>CLI `codemode` 命令：catalog / instructions / search / execute（对齐 origin/dev Code Mode）。</summary>
public static class CodeModeCommand
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task<int> ExecuteAsync(string[] args, string workspace, TextWriter stdout, TextWriter stderr)
    {
        var action = args.Length == 0 ? "catalog" : args[0].ToLowerInvariant();
        var registry = new ToolRegistry(BuiltInTools.CreateAll());
        var context = new ToolContext { WorkspaceRoot = workspace, SessionId = "cli" };
        var runtime = CodeModeToolBridge.CreateRuntime(registry, context);

        switch (action)
        {
            case "catalog":
                stdout.WriteLine(JsonSerializer.Serialize(runtime.Catalog(), JsonOpts));
                return 0;

            case "instructions":
                stdout.WriteLine(runtime.RenderInstructions());
                return 0;

            case "search":
            {
                var query = args.Length > 1 ? string.Join(' ', args[1..]) : "";
                var res = CodeModeCatalogBuilder.Search(runtime.Catalog(), query);
                stdout.WriteLine(JsonSerializer.Serialize(res, JsonOpts));
                return 0;
            }

            case "execute" or "eval":
            {
                var code = args.Length > 1 ? string.Join(' ', args[1..]) : Console.In.ReadToEnd();
                if (string.IsNullOrWhiteSpace(code))
                {
                    stderr.WriteLine("用法: codemode execute '<js>' 或从 stdin 读取脚本");
                    return 1;
                }
                var result = await runtime.ExecuteAsync(code, "cli");
                stdout.WriteLine(JsonSerializer.Serialize(result, JsonOpts));
                return result.Ok ? 0 : 1;
            }

            default:
                stderr.WriteLine("用法: codemode <catalog|instructions|search|execute> [参数]");
                return 1;
        }
    }
}
