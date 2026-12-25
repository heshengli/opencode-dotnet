using System.Text.Json;
using OpenCodeNet.Protocol;
using Xunit;

namespace OpenCodeNet.Protocol.Test;

public class EndpointCatalogBoundaryTests
{
    [Fact]
    public void Catalog_MatchesUpstreamOpenApiOperationCount()
    {
        Assert.Equal(214, EndpointCatalog.All.Count);
        Assert.Equal(214, EndpointCatalog.All.Select(e => e.Id).Distinct().Count());
        Assert.Equal(41, EndpointCatalog.Groups.Count);
    }

    /// <summary>对齐上游 test/experimental-identifiers.test.ts。</summary>
    [Fact]
    public void ExperimentalIdentifiers_MatchExperimentalUrlsOnly()
    {
        var offenders = EndpointCatalog.All
            .Where(e => e.IsExperimental != e.OperationId.StartsWith("experimental.", StringComparison.Ordinal))
            .Select(e => $"{e.OperationId} {e.Path}")
            .ToArray();
        Assert.Empty(offenders);
        Assert.True(EndpointCatalog.All.Count > 100);
        Assert.Equal(98, EndpointCatalog.All.Count(e => e.IsExperimental));
    }

    [Fact]
    public void ToOpenApiJson_OperationIdsAreUniqueAndSseTagged()
    {
        var doc = JsonDocument.Parse(ProtocolApi.MakeDefaultApi().ToOpenApiJson());
        var operations = new List<string>();
        foreach (var pathProp in doc.RootElement.GetProperty("paths").EnumerateObject())
            foreach (var method in pathProp.Value.EnumerateObject())
            {
                Assert.True(method.Value.TryGetProperty("operationId", out var id));
                operations.Add(id.GetString()!);
            }
        Assert.Equal(214, operations.Count);
        Assert.Equal(214, operations.Distinct().Count());
        Assert.Contains("event.subscribe", operations);
        Assert.Contains("experimental.browser.tunnel", operations);
    }

    [Theory]
    [InlineData("GET", "/api/agent", "agent.list")]
    [InlineData("GET", "/api/agent/codex", "agent.get")]
    [InlineData("GET", "/api/session/ses_123/message/msg_456", "session.message")]
    [InlineData("GET", "/api/experimental/artifacts/art_1/view/index.html", "artifacts.view")]
    [InlineData("GET", "/api/experimental/artifacts/art_1/view/a/b/c.txt", "artifacts.view")]
    public void Match_ExtractsParamsAndWildcard(string method, string path, string expectedId)
    {
        var matched = EndpointCatalog.Match(method, path);
        Assert.NotNull(matched);
        Assert.Equal(expectedId, matched.Endpoint.Id);
    }

    [Fact]
    public void Match_ReturnsNullForUnknownMethodOrPath()
    {
        Assert.Null(EndpointCatalog.Match("TRACE", "/api/agent"));
        Assert.Null(EndpointCatalog.Match("GET", "/api/does-not-exist"));
        Assert.Null(EndpointCatalog.Match("GET", "/api/agent/a/b"));
    }

    [Fact]
    public void Match_ExtractsPathParametersAndWildcard()
    {
        var m1 = EndpointCatalog.Match("GET", "/api/agent/my%20agent");
        Assert.NotNull(m1);
        Assert.Equal("my agent", m1.Parameters["agentID"]);
        Assert.Null(m1.Wildcard);

        var m2 = EndpointCatalog.Match("GET", "/api/experimental/artifacts/a1/view/dir/file.txt");
        Assert.NotNull(m2);
        Assert.Equal("a1", m2.Parameters["artifactID"]);
        Assert.Equal("dir/file.txt", m2.Wildcard);
    }

    [Fact]
    public void EndpointDescriptor_DerivedFlagsAreConsistent()
    {
        var subscribe = EndpointCatalog.ById("event.subscribe")!;
        Assert.True(subscribe.IsSse);
        Assert.False(subscribe.IsExperimental);
        Assert.Empty(subscribe.PathParameters);

        var pty = EndpointCatalog.ById("pty.connect")!;
        Assert.True(pty.IsWebSocket);
        Assert.Equal(["ptyID"], pty.PathParameters);

        var browser = EndpointCatalog.ById("browser.tunnel")!;
        Assert.True(browser.IsExperimental);
        Assert.Equal("experimental", EndpointCatalog.ClientNamespace(browser.Path));
        Assert.Equal("experimental.browser.tunnel", browser.OperationId);
        Assert.Null(EndpointCatalog.ClientNamespace("/api/agent"));
    }

    [Fact]
    public void GroupNamesAndOmitSets_MatchUpstreamClient()
    {
        Assert.Equal(33, EndpointCatalog.GroupNames.Count);
        Assert.Equal("file", EndpointCatalog.GroupNames["server.fs"]);
        Assert.Equal("experimental", EndpointCatalog.GroupNames["server.experimental"]);
        Assert.Equal(5, EndpointCatalog.PromiseOmitEndpoints.Count);
        Assert.Equal(10, EndpointCatalog.EffectOmitEndpoints.Count);
        Assert.Contains("config.update", EndpointCatalog.DeprecatedClientPaths);
        Assert.Equal(26, EndpointCatalog.DeprecatedClientPaths.Count);
        Assert.Equal(46, EndpointCatalog.ByGroup("server.session").Count);
        Assert.Empty(EndpointCatalog.ByGroup("nonexistent"));
    }

    [Fact]
    public void EveryErrorTag_ResolvesInProtocolErrorCatalog()
    {
        var unknown = EndpointCatalog.All
            .SelectMany(e => e.ErrorTags)
            .Where(tag => ProtocolErrorCatalog.ByTag(tag) is null)
            .Distinct()
            .ToArray();
        Assert.Empty(unknown);
        Assert.Equal(43, EndpointCatalog.All.SelectMany(e => e.ErrorTags).Distinct().Count());
    }
}
