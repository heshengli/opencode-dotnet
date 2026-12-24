using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Protocol;
using OpenCodeNet.Core.Services;
using OpenCodeNet.Core.Sessions;

namespace OpenCodeNet.Tests;

public sealed class CoreServiceTests
{
    [Fact]
    public void AgentService_ListsBuildAndPlanWithToolSets()
    {
        var agents = new AgentService().List();

        Assert.Equal(2, agents.Count);
        var build = agents.Single(a => a.Name == "build");
        var plan = agents.Single(a => a.Name == "plan");
        Assert.True(build.Tools.Count >= 6);
        Assert.True(plan.Tools.Count >= 3 && !plan.Tools.Contains("bash") && !plan.Tools.Contains("patch"));
        Assert.Contains("read", plan.Tools);
        Assert.Contains("grep", plan.Tools);
    }

    [Fact]
    public void ModelService_FiltersByProvider()
    {
        var models = new ModelService();

        Assert.NotEmpty(models.List());
        Assert.All(models.List("opencode-free"), m => Assert.Equal("opencode-free", m.Provider));
        Assert.NotNull(models.Get("big-pickle"));
    }

    [Fact]
    public async Task SessionService_ExportImportDeleteWorks()
    {
        using var ws = new TempDir();
        var service = new SessionService(ws.Root);
        var session = Session.New(AgentKind.Build, "fake");
        session.Messages.Add(ChatMessage.User("hello"));
        await new SessionStore(ws.Root).SaveAsync(session);

        var exported = await service.ExportAsync(session.Id);
        Assert.Contains("hello", exported);

        Assert.True(service.Delete(session.Id));
        Assert.Null(await service.GetAsync(session.Id));

        var imported = await service.ImportAsync(exported);
        Assert.NotNull(imported);
        Assert.Equal(session.Id, imported!.Id);
        Assert.Equal(1, service.Stats().Sessions);
    }

    [Fact]
    public void EventEnvelope_DurableCarriesEnvelope()
    {
        var ev = EventEnvelope.Durable("session.created", new { id = "s1" }, "s1", 1);

        Assert.Equal(EventDurability.Durable, ev.Durability);
        Assert.Equal("s1", ev.AggregateId);
        Assert.Equal(1, ev.Seq);
        Assert.True(EventCatalog.IsKnown("step.started"));
    }
}
