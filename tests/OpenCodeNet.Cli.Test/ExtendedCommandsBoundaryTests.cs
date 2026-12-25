using System.Text.Json;
using OpenCodeNet.Cli.Commands;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Sessions;

namespace OpenCodeNet.Tests;

/// <summary>T3：ExtendedCommands 各子命令（config/auth/mcp/plugin/session/automation/worktree/debug）边界与错误路径。</summary>
public sealed class ExtendedCommandsBoundaryTests : IDisposable
{
    private readonly TempDir _ws = new();
    public void Dispose() => _ws.Dispose();

    private async Task<(int Code, string Out, string Err)> Run(string cmd, params string[] args)
    {
        var o = new StringWriter(); var e = new StringWriter();
        var code = await ExtendedCommands.ExecuteAsync(cmd, args, _ws.Root, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private async Task<Session> SeedSession(string title, params string[] contents)
    {
        using (var store = new SessionStore(_ws.Root))
        {
            var s = Session.New(AgentKind.Build, "test-model");
            s.Title = title;
            foreach (var c in contents) s.Messages.Add(ChatMessage.User(c));
            await store.SaveAsync(s);
            return s;
        }
    }

    [Fact]
    public async Task Config_ListGetSources_ReflectWorkspaceFiles()
    {
        _ws.Write("opencode-net.json", """{"model":"demo-model","baseUrl":"https://example.invalid/v1","maxSteps":7}""");
        _ws.Write("AGENTS.md", "# workspace rules");

        var list = await Run("CONFIG", "list");
        Assert.Equal(0, list.Code);
        using var doc = JsonDocument.Parse(list.Out);
        Assert.Equal("demo-model", doc.RootElement.GetProperty("Model").GetString());
        Assert.Equal(7, doc.RootElement.GetProperty("MaxSteps").GetInt32());

        var get = await Run("config", "get");
        Assert.Equal(0, get.Code);
        Assert.Equal(list.Out, get.Out);

        var sources = await Run("config", "sources");
        Assert.Equal(0, sources.Code);
        Assert.Contains("[loaded] " + Path.Combine(_ws.Root, "opencode-net.json"), sources.Out);
        Assert.Contains("[loaded] " + Path.Combine(_ws.Root, "AGENTS.md"), sources.Out);
        Assert.Contains("[missing] " + Path.Combine(_ws.Root, ".opencode-net", "desktop-settings.json"), sources.Out);
    }

    [Fact]
    public async Task Config_UnknownSubcommand_ReturnsOne()
    {
        var r = await Run("config", "bogus");
        Assert.Equal(1, r.Code);
        Assert.Contains("未知 config 子命令", r.Err);
    }

    [Fact]
    public async Task Auth_Status_HandlesAnonymousSignedInAndCorruptCredentials()
    {
        var anon = await Run("auth", "status");
        Assert.Equal(0, anon.Code);
        Assert.Contains("匿名", anon.Out);

        var path = _ws.Write(".opencode-net/account.json", """{"kind":"opencode","email":"dev@example.com"}""");
        var signed = await Run("auth", "status");
        Assert.Equal(0, signed.Code);
        Assert.Contains("opencode", signed.Out);
        Assert.Contains("dev@example.com", signed.Out);

        File.WriteAllText(path, "{not-json");
        var corrupt = await Run("auth", "status");
        Assert.Equal(0, corrupt.Code);
        Assert.Contains("凭据损坏", corrupt.Out);

        Assert.Equal(0, (await Run("auth", "logout")).Code);
        Assert.False(File.Exists(path));
        Assert.Contains("登录请使用桌面端", (await Run("auth", "login")).Out);
    }

    [Fact]
    public async Task Mcp_ListAndUnknownSubcommand()
    {
        Assert.Contains("未配置 MCP 服务器", (await Run("mcp", "list")).Out);

        _ws.Write("opencode-net.json", """{"mcp":{"fs":{"type":"stdio","command":"npx"}}}""");
        var list = await Run("mcp");
        Assert.Equal(0, list.Code);
        Assert.Contains("fs\tstdio\tnpx", list.Out);

        var bad = await Run("mcp", "start");
        Assert.Equal(1, bad.Code);
        Assert.Contains("未知 mcp 子命令", bad.Out);
    }

    [Fact]
    public async Task Plugin_List_CountsDirectoriesAndInstructions()
    {
        Directory.CreateDirectory(Path.Combine(_ws.Root, ".opencode-net", "plugins", "p1"));
        Directory.CreateDirectory(Path.Combine(_ws.Root, ".opencode-net", "plugins", "p2"));
        Directory.CreateDirectory(Path.Combine(_ws.Root, ".opencode-net", "skills", "s1"));
        _ws.Write("AGENTS.md", "be concise and careful");

        var r = await Run("plugin", "list");
        Assert.Equal(0, r.Code);
        Assert.Contains("(2 个)", r.Out);
        Assert.Contains("(1 个)", r.Out);
        Assert.Contains("指令: be concise and careful...", r.Out);

        var bad = await Run("plugin", "install");
        Assert.Equal(1, bad.Code);
        Assert.Contains("未知 plugin 子命令", bad.Out);
    }

    [Fact]
    public async Task Session_Search_RequiresQueryAndMatchesMessageContent()
    {
        var s = await SeedSession("检索测试", "hello unique-token world");
        var usage = await Run("session", "search");
        Assert.Equal(1, usage.Code);
        Assert.Contains("用法", usage.Err);

        var hit = await Run("session", "search", "unique-token");
        Assert.Equal(0, hit.Code);
        Assert.Contains(s.Id, hit.Out);
        Assert.Contains("unique-token", hit.Out);
    }

    [Fact]
    public async Task Session_Fork_Revert_Rename_And_Export()
    {
        var s = await SeedSession("原始会话", "第一条", "第二条", "第三条");

        var forked = await Run("session", "fork", s.Id, "1");
        Assert.Equal(0, forked.Code);
        Assert.NotEqual(s.Id, forked.Out.Trim());

        var renamed = await Run("session", "rename", s.Id, "新标题");
        Assert.Equal(0, renamed.Code);
        Assert.Contains("已重命名", renamed.Out);

        var reverted = await Run("session", "revert", s.Id, "1");
        Assert.Equal(0, reverted.Code);
        Assert.Contains("已回退到 1 条消息", reverted.Out);

        var exported = await Run("session", "export", s.Id);
        Assert.Equal(0, exported.Code);
        using var doc = JsonDocument.Parse(exported.Out);
        Assert.Equal("新标题", doc.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Session_MissingArgumentsAndUnknownTargets_ReturnOne()
    {
        Assert.Equal(1, (await Run("session", "fork")).Code);
        Assert.Equal(1, (await Run("session", "fork", "no-such-session")).Code);
        Assert.Equal(1, (await Run("session", "revert", "id", "not-an-int")).Code);
        Assert.Equal(1, (await Run("session", "revert", "no-such-session", "0")).Code);
        Assert.Equal(1, (await Run("session", "rename", "no-such-session", "title")).Code);
        Assert.Equal(1, (await Run("session", "export")).Code);
        Assert.Equal(1, (await Run("session", "unknown")).Code);
    }

    [Fact]
    public async Task Automation_FullLifecycleAndValidation()
    {
        var add = await Run("automation", "add", "巡检", "检查服务", "cron", "0 8 * * *");
        Assert.Equal(0, add.Code);
        var id = add.Out.Trim();

        var list = await Run("automation", "list");
        Assert.Contains("on\tcron\t巡检", list.Out);
        Assert.Contains(id, list.Out);

        Assert.Contains("已更新", (await Run("automation", "disable", id)).Out);
        Assert.Contains("off\tcron\t巡检", (await Run("automation", "list")).Out);
        Assert.Equal(0, (await Run("automation", "enable", id)).Code);
        Assert.Contains("已删除", (await Run("automation", "remove", id)).Out);
        Assert.Contains("不存在", (await Run("automation", "remove", id)).Out);

        Assert.Equal(1, (await Run("automation", "add", "仅名称")).Code);
        Assert.Equal(1, (await Run("automation", "unknown")).Code);
    }

    [Fact]
    public async Task Worktree_WithoutGitRepo_HandlesListAddRemoveAndInvalidArgs()
    {
        var list = await Run("worktree", "list");
        Assert.Equal(0, list.Code);

        var add = await Run("worktree", "add", "wt-demo", "feature/demo");
        Assert.Equal(1, add.Code);
        Assert.Contains("不是 Git 仓库", add.Out);

        var rm = await Run("worktree", "remove", "wt-demo");
        Assert.Equal(1, rm.Code);
        Assert.Contains("不是 Git 仓库", rm.Out);

        Assert.Equal(1, (await Run("worktree", "add")).Code);
        Assert.Equal(1, (await Run("worktree", "remove")).Code);
        Assert.Equal(1, (await Run("worktree", "unknown")).Code);
    }

    [Fact]
    public async Task Debug_PathsPoliciesAndUnknownSubcommand()
    {
        var paths = await Run("debug", "paths");
        Assert.Equal(0, paths.Code);
        var lines = paths.Out.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.Equal(Path.Combine(_ws.Root, ".opencode-net", "blobs"), lines[^1].Trim());

        var policies = await Run("debug", "policies");
        Assert.Equal(0, policies.Code);
        Assert.Contains("provider.use(openai)=True", policies.Out);

        var bad = await Run("debug", "heap-dump");
        Assert.Equal(1, bad.Code);
        Assert.Contains("未知 debug 子命令", bad.Out);
    }

    [Fact]
    public async Task DebugDb_StatusSchemaTablesImportAndCustomPath()
    {
        var dbPath = Path.Combine(_ws.Root, ".opencode-net", "custom.db");
        var status = await Run("debug", "db", "status", "--db", dbPath);
        Assert.Equal(0, status.Code);
        using (var doc = JsonDocument.Parse(status.Out))
        {
            Assert.True(doc.RootElement.GetProperty("Bootstrapped").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("tables").GetInt32() > 0);
        }
        Assert.True(File.Exists(dbPath));

        var schema = await Run("debug", "db", "schema");
        Assert.Equal(0, schema.Code);
        Assert.Contains("CREATE TABLE", schema.Out);

        var tables = await Run("debug", "db", "tables", "--db", dbPath);
        Assert.Equal(0, tables.Code);
        Assert.Contains("session", tables.Out);

        var imported = await Run("debug", "db", "import", "--db", dbPath);
        Assert.Equal(0, imported.Code);
        Assert.Contains("已导入", imported.Out);

        var bad = await Run("debug", "db", "drop");
        Assert.Equal(1, bad.Code);
        Assert.Contains("未知 debug db 子命令", bad.Out);
    }
}
