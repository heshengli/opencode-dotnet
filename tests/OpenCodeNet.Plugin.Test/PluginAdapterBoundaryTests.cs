using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace OpenCodeNet.Plugin.Test;

public class PluginAdapterBoundaryTests
{
    private static PluginContext NewContext() => new(
        new PluginOptions(Path.GetTempPath()),
        new PluginScope(),
        new InMemoryStorageDomain(),
        new PermissionDomain(),
        new WorktreeDomain());

    [Fact]
    public void ProjectLeavesMessagesWithoutNativeUntouched()
    {
        var node = JsonNode.Parse("""{"role":"user","content":[{"type":"text","text":"hi"}]}""");
        var projected = PluginMessage.Project(node)!.AsObject();
        Assert.False(projected.ContainsKey("providerMetadata"));
        Assert.Equal("hi", projected["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void ProjectExposesNativeAsProviderMetadataOnMessageAndParts()
    {
        var node = JsonNode.Parse("""
            {"role":"assistant","native":{"anthropic":{"id":"m1"}},"content":[
              {"type":"text","text":"ok","native":{"cache":true}},
              {"type":"tool-call","id":"c1"}
            ]}
            """);
        var projected = PluginMessage.Project(node)!.AsObject();
        Assert.Equal("m1", projected["providerMetadata"]!["anthropic"]!["id"]!.GetValue<string>());
        Assert.Equal("m1", projected["native"]!["anthropic"]!["id"]!.GetValue<string>());
        Assert.True(projected["content"]![0]!["providerMetadata"]!["cache"]!.GetValue<bool>());
        Assert.False(projected["content"]![1]!.AsObject().ContainsKey("providerMetadata"));
        Assert.Null(node!["providerMetadata"]);
    }

    [Fact]
    public void ProjectJsonElementOverloadRoundTrips()
    {
        var element = JsonSerializer.SerializeToElement(new { native = new { openai = new { log = 42 } }, content = Array.Empty<object>() });
        var projected = PluginMessage.Project(element);
        Assert.Equal(42, projected.GetProperty("providerMetadata").GetProperty("openai").GetProperty("log").GetInt32());
    }

    [Fact]
    public void IsMissingSessionRecognizesJsonElement()
    {
        var element = JsonSerializer.SerializeToElement(new { _tag = "Session.NotFoundError", sessionID = "ses_123" });
        Assert.True(PluginAdapter.IsMissingSession(element));
    }

    [Fact]
    public void IsMissingSessionRecognizesDictionaryAndTypedObject()
    {
        Assert.True(PluginAdapter.IsMissingSession(new Dictionary<string, object?> { ["_tag"] = "Session.NotFoundError", ["sessionID"] = "ses_1" }));
        Assert.True(PluginAdapter.IsMissingSession(new { _tag = "Session.NotFoundError", sessionID = "ses_2" }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other")]
    public void IsMissingSessionRejectsWrongTag(string? tag)
    {
        var element = JsonSerializer.SerializeToElement(new { _tag = tag, sessionID = "ses_1" });
        Assert.False(PluginAdapter.IsMissingSession(element));
    }

    [Fact]
    public void IsMissingSessionRequiresSessionID()
    {
        Assert.False(PluginAdapter.IsMissingSession(JsonSerializer.SerializeToElement(new { _tag = "Session.NotFoundError" })));
    }

    [Fact]
    public void FromPromiseTracksAsyncCleanupInContextScope()
    {
        var order = new List<string>();
        var context = NewContext();
        var plugin = new PluginAdapter.PromisePlugin("demo", ctx =>
        {
            ctx.Scope.Track(() => order.Add("hook"));
            return () => { order.Add("cleanup"); return Task.CompletedTask; };
        });
        var definition = PluginAdapter.FromPromise(plugin);
        PluginHostRuntime.Load(definition, () => context);
        context.Scope.Dispose();
        Assert.Equal(["cleanup", "hook"], order);
    }

    [Fact]
    public void FromPromiseAllowsNullCleanup()
    {
        var context = NewContext();
        var definition = PluginAdapter.FromPromise(new PluginAdapter.PromisePlugin("demo", _ => null));
        PluginHostRuntime.Load(definition, () => context);
        context.Scope.Dispose();
    }

    [Fact]
    public void FromPromisePropagatesSetupFailure()
    {
        var context = NewContext();
        var definition = PluginAdapter.FromPromise(new PluginAdapter.PromisePlugin("demo", _ => throw new InvalidOperationException("boom")));
        Assert.Throws<InvalidOperationException>(() => PluginHostRuntime.Load(definition, () => context));
        Assert.Throws<ObjectDisposedException>(() => context.Scope.Track(() => { }));
    }

    [Fact]
    public void DefaultRpcErrorOmitsNullData()
    {
        var result = PluginAdapter.DefaultRpcError("NotFound", "missing");
        Assert.Equal("NotFound", result["type"]);
        Assert.Equal("missing", result["message"]);
        Assert.False(result.ContainsKey("data"));
        Assert.Equal(7, PluginAdapter.DefaultRpcError("Bad", "bad", 7)["data"]);
    }

    [Fact]
    public void HostRpcErrorUsesFactory()
    {
        var error = PluginAdapter.HostRpcError((type, message, data) => new ReturnedRpcError(type, message, data), "Denied", "no", 1);
        var returned = Assert.IsType<ReturnedRpcError>(error);
        Assert.Equal("Denied", returned.Type);
        Assert.Equal("no", returned.Message);
        Assert.Equal(1, returned.Data);
    }

    [Fact]
    public async Task StreamSubscriptionsCloseAllAndAreIdempotent()
    {
        var closed = 0;
        var subs = new PluginAdapter.StreamSubscriptions();
        var reg = subs.Add(() => { closed++; return Task.CompletedTask; });
        subs.Add(() => { closed++; return Task.CompletedTask; });
        reg.Dispose();
        await subs.CloseAllAsync();
        await subs.CloseAllAsync();
        Assert.Equal(1, closed);
        Assert.Throws<ObjectDisposedException>(() => subs.Add(() => Task.CompletedTask));
    }

    [Fact]
    public async Task AdaptStreamTracksSubscriptionAndCancellation()
    {
        var subs = new PluginAdapter.StreamSubscriptions();
        async IAsyncEnumerable<int> Source([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 3; i++)
            {
                ct.ThrowIfCancellationRequested();
                yield return i;
                await Task.Yield();
            }
        }
        var items = new List<int>();
        await foreach (var value in PluginAdapter.AdaptStream(Source(), subs)) items.Add(value);
        Assert.Equal([0, 1, 2], items);
        await subs.CloseAllAsync();
    }
}
