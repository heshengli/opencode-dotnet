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
        Assert.Contains(agents, a => a.Name == "build" && a.Tools.Count == 6);
        Assert.Contains(agents, a => a.Name == "plan" && a.Tools.Count == 3 && !a.Tools.Contains("bash"));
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
