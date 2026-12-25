using System.Text.Json;
using OpenCodeNet.Protocol;
using Xunit;

namespace OpenCodeNet.Protocol.Test;

public class ProtocolApiBoundaryTests
{
    [Fact]
    public void MakeDefaultApi_MountsAllGroupsAndTopLevelMiddleware()
    {
        var api = ProtocolApi.MakeDefaultApi();
        Assert.Equal(41, api.Groups.Count);
        Assert.Equal(214, api.Endpoints.Count);
        Assert.Equal([MiddlewareKind.Authorization, MiddlewareKind.SchemaError], api.TopLevelMiddleware);
        Assert.Equal("opencode HttpApi", ProtocolApi.Title);
        Assert.Equal("0.0.1", ProtocolApi.Version);
    }

    [Theory]
    [InlineData("server.agent", true, false, false)]
    [InlineData("server.session", false, true, true)]
    [InlineData("server.permission", false, true, false)]
    [InlineData("server.event", false, false, false)]
    [InlineData("server.config", true, false, false)]
    public void GroupMiddleware_PlacementMatchesUpstreamApi(
        string name, bool location, bool sessionLocation, bool formLocation)
    {
        var group = ProtocolApi.MakeDefaultApi().Group(name);
        Assert.NotNull(group);
        Assert.Equal(location, group.Middleware.Contains(MiddlewareKind.Location));
        Assert.Equal(sessionLocation, group.Middleware.Contains(MiddlewareKind.SessionLocation));
        Assert.Equal(formLocation, group.Middleware.Contains(MiddlewareKind.FormLocation));
    }

    [Fact]
    public void MakeApi_CanRegisterCustomEventGroup()
    {
        var api = ProtocolApi.MakeApi("server.event.custom");
        Assert.Contains(api.Groups, g => g.Name == "server.event.custom");
        Assert.Equal(42, api.Groups.Count);
    }

    [Fact]
    public void ToOpenApiJson_ContainsInfoPathsParametersAndResponses()
    {
        var doc = JsonDocument.Parse(ProtocolApi.MakeDefaultApi().ToOpenApiJson());
        var root = doc.RootElement;
        Assert.Equal("3.0.3", root.GetProperty("openapi").GetString());
        Assert.Equal("opencode HttpApi", root.GetProperty("info").GetProperty("title").GetString());
        var operations = root.GetProperty("paths").EnumerateObject()
            .Sum(p => p.Value.EnumerateObject().Count());
        Assert.Equal(214, operations);

        var agent = root.GetProperty("paths").GetProperty("/api/agent/:agentID").GetProperty("get");
        Assert.Equal("agent.get", agent.GetProperty("operationId").GetString());
        var parameters = agent.GetProperty("parameters");
        Assert.Equal(1, parameters.GetArrayLength());
        Assert.Equal("agentID", parameters[0].GetProperty("name").GetString());
        Assert.Equal("path", parameters[0].GetProperty("in").GetString());
        Assert.True(agent.GetProperty("responses").TryGetProperty("404", out _));
    }

    [Fact]
    public void ProtocolMiddleware_ErrorsAndServiceKeysMatchUpstream()
    {
        Assert.Equal(5, ProtocolMiddleware.All.Count);
        Assert.Equal(["UnauthorizedError"], ProtocolMiddleware.ErrorsOf(MiddlewareKind.Authorization));
        Assert.Equal(["InvalidRequestError"], ProtocolMiddleware.ErrorsOf(MiddlewareKind.SchemaError));
        Assert.Equal(["LocationNotFoundError"], ProtocolMiddleware.ErrorsOf(MiddlewareKind.Location));
        Assert.Equal(3, ProtocolMiddleware.ErrorsOf(MiddlewareKind.SessionLocation).Count);
        Assert.Equal("@opencode/HttpApiAuthorization", ProtocolMiddleware.ServiceKey(MiddlewareKind.Authorization));
        Assert.Equal("@opencode/client/LocationMiddleware", ProtocolMiddleware.ServiceKey(MiddlewareKind.Location));
        Assert.Equal("@opencode/client/FormLocationMiddleware", ProtocolMiddleware.ServiceKey(MiddlewareKind.FormLocation));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProtocolMiddleware.ServiceKey((MiddlewareKind)99));
    }
}
