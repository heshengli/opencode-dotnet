using System.Text.Json;
using OpenCodeNet.Protocol;
using Xunit;

namespace OpenCodeNet.Protocol.Test;

public class SimulationBoundaryTests
{
    [Fact]
    public void JsonRpcConstants_MatchUpstream()
    {
        Assert.Equal("2.0", Simulation.JsonRpcVersion);
        Assert.Equal(1, Simulation.ProtocolVersion);
        Assert.Equal("terminal", Simulation.DefaultSurface);
        Assert.Equal("simulation.handshake", Simulation.HandshakeMethod);
        Assert.Equal(12, Simulation.FrontendCapabilities.Count);
        Assert.Equal(13, Simulation.BackendCapabilities.Count);
        Assert.Equal(3, Simulation.TerminalCapabilities.Count);
        Assert.Equal(2, Simulation.ImageCapabilities.Count);
        Assert.Equal(12, Simulation.UiRpcMethods.Count);
        Assert.Equal(10, Simulation.BackendRpcMethods.Count);
        Assert.Equal(4, Simulation.FinishReasons.Count);
    }

    [Fact]
    public void SuccessAndFailure_HandleNotificationAndErrorSemantics()
    {
        var ok = Simulation.Success("req-1", new { value = 42 });
        Assert.NotNull(ok);
        Assert.True(ok.IsSuccess);
        Assert.Equal("req-1", ok.Id);
        Assert.Equal(42, ok.Result!.Value.GetProperty("value").GetInt32());

        Assert.Null(Simulation.Success(null, new { value = 42 }));
        var failure = Simulation.Failure(7, new InvalidOperationException("bad"));
        Assert.False(failure.IsSuccess);
        Assert.Equal(7, failure.Id);
        Assert.Equal(-32000, failure.Error!.Code);
        Assert.Equal("bad", failure.Error.Message);
        Assert.Null(Simulation.Failure(null, "nope").Id);
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"ui.state"}""", "ui.state", 1L)]
    [InlineData("""{"jsonrpc":"2.0","id":"a","method":"ui.snapshot","params":{"x":1}}""", "ui.snapshot", null)]
    [InlineData("""{"jsonrpc":"2.0","method":"ui.press"}""", "ui.press", null)]
    public void DecodeRequest_ParsesValidRequests(string json, string method, long? numericId)
    {
        var req = Simulation.DecodeRequest(json);
        Assert.NotNull(req);
        Assert.Equal(method, req.Method);
        if (numericId.HasValue) Assert.Equal(numericId.Value, req.Id);
    }

    [Theory]
    [InlineData("""{"jsonrpc":"1.0","id":1,"method":"ui.state"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1}""")]
    [InlineData("""{"jsonrpc":"2.0","id":{},"method":"ui.state"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":123}""")]
    [InlineData("not json")]
    public void DecodeRequest_RejectsInvalidRequests(string json)
    {
        Assert.Null(Simulation.DecodeRequest(json));
    }

    private static Simulation.HandshakeParams Params(
        string role = "ui", IReadOnlyList<int>? versions = null,
        IReadOnlyList<string>? required = null, IReadOnlyList<string>? optional = null) =>
        new(new Simulation.Identity("client", "1.0"), role, versions ?? [1],
            required ?? [], optional ?? []);

    [Fact]
    public void HandshakeParams_ValidatesRolesAndUniqueness()
    {
        Assert.True(Simulation.HandshakeParams.IsValidRole("ui"));
        Assert.True(Simulation.HandshakeParams.IsValidRole("backend"));
        Assert.False(Simulation.HandshakeParams.IsValidRole("other"));
        Assert.True(Params().IsValid);
        Assert.False(Params("other").IsValid);
        Assert.False(Params(versions: [1, 1]).IsValid);
        Assert.False(Params(versions: [0]).IsValid);
        Assert.False(Params(versions: []).IsValid);
        Assert.False(Params(required: ["a", "a"]).IsValid);
        Assert.False(Params(optional: ["", "b"]).IsValid);
        Assert.False(new Simulation.HandshakeParams(new Simulation.Identity("", "1"), "ui", [1], [], []).IsValid);
    }

    [Fact]
    public void HandshakeDispatch_ChecksRoleVersionCapabilitiesInOrder()
    {
        var action = new Simulation.DispatchAction("ui", new Simulation.Identity("opencode", "1"),
            ["ui.type", "ui.press"], "terminal");
        var resp = Simulation.Dispatch(action, Params(required: ["ui.type"]));
        Assert.Equal(1, resp.ProtocolVersion);
        Assert.Equal("ui", resp.Role);
        Assert.Equal("terminal", resp.Surface);
        Assert.Contains("ui.type", resp.Capabilities);

        var roleErr = Assert.Throws<Simulation.HandshakeException>(
            () => Simulation.Dispatch(action, Params("backend")));
        Assert.Equal("SimulationHandshake.RoleMismatchError", roleErr.Tag);

        var versionErr = Assert.Throws<Simulation.HandshakeException>(
            () => Simulation.Dispatch(action, Params(versions: [99])));
        Assert.Equal("SimulationHandshake.UnsupportedProtocolError", versionErr.Tag);

        var capErr = Assert.Throws<Simulation.HandshakeException>(
            () => Simulation.Dispatch(action, Params(required: ["ui.snapshot"])));
        Assert.Equal("SimulationHandshake.MissingCapabilityError", capErr.Tag);
        Assert.Contains("ui.snapshot", capErr.Message);
    }

    [Fact]
    public void SurfaceOf_DefaultsToTerminal()
    {
        Assert.Equal("terminal", Simulation.SurfaceOf(null));
        Assert.Equal("terminal", Simulation.SurfaceOf(""));
        Assert.Equal("image", Simulation.SurfaceOf("image"));
    }

    private static Simulation.ToolRegistration Tool(string name, string? ns = null, bool? codemode = null) =>
        new(name, "desc", new Dictionary<string, object?>(), ns, codemode);

    [Fact]
    public void ToolRegistration_ProviderSafeNamesAndExposedNames()
    {
        Assert.True(Tool("read_file").IsProviderSafeName);
        Assert.False(Tool("bad name").IsProviderSafeName);
        Assert.True(Tool("read", "mcp.github").IsProviderSafeNamespace);
        Assert.False(Tool("read", "mcp..github").IsProviderSafeNamespace);
        Assert.Equal("mcp_github_read", Tool("read", "mcp.github").ExposedName);
        Assert.Equal("read", Tool("read").ExposedName);
    }

    [Fact]
    public void ValidateToolAttach_RejectsUnsafeDuplicateAndReservedExecute()
    {
        Assert.Null(Simulation.ValidateToolAttach([Tool("read"), Tool("write", "ns")]));
        Assert.Contains("provider-safe", Simulation.ValidateToolAttach([Tool("bad name")])!);
        Assert.Contains("unique", Simulation.ValidateToolAttach([Tool("a", "ns"), Tool("a", "ns")])!);
        Assert.Contains("reserved", Simulation.ValidateToolAttach([Tool("execute", null, false)])!);
        Assert.Null(Simulation.ValidateToolAttach([Tool("execute", null, true)]));
    }

    [Fact]
    public void ValidateSemanticSnapshot_ChecksIdsElementsParentAndCycle()
    {
        var ok = new[]
        {
            new Simulation.SemanticNode("root", 1),
            new Simulation.SemanticNode("child", 2, "root"),
        };
        Assert.Null(Simulation.ValidateSemanticSnapshot(ok));
        Assert.Contains("unique", Simulation.ValidateSemanticSnapshot([
            new Simulation.SemanticNode("a", 1), new Simulation.SemanticNode("a", 2)])!);
        Assert.Contains("elements must be unique", Simulation.ValidateSemanticSnapshot([
            new Simulation.SemanticNode("a", 1), new Simulation.SemanticNode("b", 1)])!);
        Assert.Contains("parents must reference", Simulation.ValidateSemanticSnapshot([
            new Simulation.SemanticNode("a", 1, "missing")])!);
        Assert.Contains("acyclic", Simulation.ValidateSemanticSnapshot([
            new Simulation.SemanticNode("a", 1, "b"), new Simulation.SemanticNode("b", 2, "a")])!);
    }
}
