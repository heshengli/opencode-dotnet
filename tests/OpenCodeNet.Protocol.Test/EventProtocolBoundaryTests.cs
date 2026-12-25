using System.Text.Json;
using OpenCodeNet.Protocol;
using Xunit;

namespace OpenCodeNet.Protocol.Test;

/// <summary>对齐上游 test/event.test.ts 的分类逻辑。</summary>
public class EventProtocolBoundaryTests
{
    private static readonly HashSet<string> NativeEvents = new(StringComparer.Ordinal)
    {
        "mcp.status.changed", "mcp.resources.changed", "session.updated",
    };

    [Theory]
    [InlineData("server.connected", true)]
    [InlineData("mcp.status.changed", true)]
    [InlineData("mcp.resources.changed", true)]
    [InlineData("rpc.tool.call", true)]
    [InlineData("mcp.tools.changed", false)]
    [InlineData("acme.updated", false)]
    public void IsOpenCodeEvent_ClassifiesPublicEventsByType(string type, bool expected)
    {
        Assert.Equal(expected, EventProtocol.IsOpenCodeEvent(type, NativeEvents));
        Assert.Equal(type == "server.connected" || type.StartsWith("rpc.", StringComparison.Ordinal),
            EventProtocol.IsOpenCodeEvent(type));
    }

    [Fact]
    public void EventSubscribeQuery_AllowsSelectedTypesPlusServerConnected()
    {
        var query = new EventProtocol.EventSubscribeQuery(["session.updated"]);
        Assert.True(query.Allows("session.updated"));
        Assert.True(query.Allows("server.connected"));
        Assert.True(query.Allows("rpc.custom.method"));
        Assert.False(query.Allows("mcp.status.changed"));

        var all = new EventProtocol.EventSubscribeQuery();
        Assert.True(all.Allows("anything"));
        Assert.True(new EventProtocol.EventSubscribeQuery([]).Allows("anything"));
    }

    [Fact]
    public void ToSseData_EncodesWireShape()
    {
        var ev = new EventProtocol.V2Event("evt_1", 1234.5, "server.connected",
            new Dictionary<string, object?> { ["stream"] = "s1" },
            new Dictionary<string, object?> { ["k"] = "v" }, "loc_1");
        var line = EventProtocol.ToSseData(ev);
        Assert.StartsWith("data: ", line);
        using var doc = JsonDocument.Parse(line["data: ".Length..]);
        Assert.Equal("evt_1", doc.RootElement.GetProperty("id").GetString());
        Assert.Equal("server.connected", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(1234.5, doc.RootElement.GetProperty("created").GetDouble());
        Assert.Equal("s1", doc.RootElement.GetProperty("data").GetProperty("stream").GetString());
        Assert.Equal("v", doc.RootElement.GetProperty("metadata").GetProperty("k").GetString());
        Assert.Equal("loc_1", doc.RootElement.GetProperty("location").GetString());
    }
}
