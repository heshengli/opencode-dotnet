using System.Text.Json;
using OpenCodeNet.Protocol;
using Xunit;

namespace OpenCodeNet.Protocol.Test;

public class ProtocolErrorsBoundaryTests
{
    [Fact]
    public void Catalog_CoversUpstreamErrorsAndGroupLocalErrors()
    {
        Assert.Equal(47, ProtocolErrorCatalog.All.Count);
        Assert.Equal(47, ProtocolErrorCatalog.All.Select(d => d.Tag).Distinct().Count());
        Assert.Equal("LocationNotFoundError", ProtocolErrorCatalog.All[0].Tag);
    }

    [Theory]
    [InlineData("LocationNotFoundError", 404)]
    [InlineData("InvalidRequestError", 400)]
    [InlineData("UnauthorizedError", 401)]
    [InlineData("ForbiddenError", 403)]
    [InlineData("SessionBusyError", 409)]
    [InlineData("UnsupportedModelError", 422)]
    [InlineData("PtyFeatureUnsupportedError", 501)]
    [InlineData("VcsInitNotSupportedError", 501)]
    [InlineData("InstructionEntryValueTooLargeError", 413)]
    [InlineData("WorktreeError", 400)]
    [InlineData("SimulationRequestError", 500)]
    public void ByTag_ReturnsExpectedHttpStatus(string tag, int status)
    {
        var def = ProtocolErrorCatalog.ByTag(tag);
        Assert.NotNull(def);
        Assert.Equal(status, def.HttpStatus);
    }

    [Fact]
    public void ByTag_UnknownReturnsNull()
    {
        Assert.Null(ProtocolErrorCatalog.ByTag("NoSuchError"));
        Assert.NotEmpty(ProtocolErrorCatalog.ByStatus(404));
        Assert.Empty(ProtocolErrorCatalog.ByStatus(599));
    }

    [Fact]
    public void Create_UsesCatalogStatusAndRejectsUnknownTag()
    {
        var err = ProtocolError.Create("SessionNotFoundError", "session missing",
            new Dictionary<string, object?> { ["sessionID"] = "ses_1" });
        Assert.Equal("SessionNotFoundError", err.Tag);
        Assert.Equal(404, err.HttpStatus);
        Assert.Equal("session missing", err.Message);
        Assert.Equal("ses_1", err.Details["sessionID"]);

        Assert.Throws<ArgumentException>(() => ProtocolError.Create("NoSuchError", "x"));
    }

    [Fact]
    public void ToJsonFromJson_RoundTripsWithCamelCaseFields()
    {
        var original = ProtocolError.Create("ProviderRequestError", "upstream failed",
            new Dictionary<string, object?>
            {
                ["providerID"] = "anthropic",
                ["status"] = 429,
                ["retryAfterMs"] = 1500L,
                ["ok"] = false,
            });
        var json = original.ToJson();
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("ProviderRequestError", doc.RootElement.GetProperty("_tag").GetString());
        Assert.Equal("anthropic", doc.RootElement.GetProperty("providerID").GetString());

        var restored = ProtocolError.FromJson(json);
        Assert.Equal("ProviderRequestError", restored.Tag);
        Assert.Equal(502, restored.HttpStatus);
        Assert.Equal("upstream failed", restored.Message);
        Assert.Equal("anthropic", restored.Details["providerID"]);
        Assert.Equal(429L, restored.Details["status"]);
        Assert.Equal(1500L, restored.Details["retryAfterMs"]);
        Assert.Equal(false, restored.Details["ok"]);
    }

    [Fact]
    public void FromJson_UnknownTagFallsBackToUnknownErrorStatus()
    {
        var err = ProtocolError.FromJson("""{"_tag":"MysteryError","message":"boom"}""");
        Assert.Equal("MysteryError", err.Tag);
        Assert.Equal(500, err.HttpStatus);
        Assert.Equal("boom", err.Message);

        var untagged = ProtocolError.FromJson("""{"message":"plain"}""");
        Assert.Equal("UnknownError", untagged.Tag);
        Assert.Equal(500, untagged.HttpStatus);
    }
}
