using OpenCodeNet.PluginBrowser;

namespace OpenCodeNet.PluginBrowser.Test;

public class BrowserSecurityBoundaryTests
{
    [Fact]
    public void EgressPolicyBlocksMetadataLinkLocalAndTransitionBypasses()
    {
        var policy = EgressPolicy.MakePolicy(new AttachmentPolicyOptions(AllowPrivateLan: true));
        (string Host, int Port, string Ip)[] blocked =
        [
            ("169.254.169.254", 80, "169.254.169.254"),
            ("169.254.170.2", 80, "169.254.170.2"),
            ("100.100.100.200", 80, "100.100.100.200"),
            ("metadata.google.internal", 80, "169.254.169.254"),
            ("metadata.goog", 80, "1.1.1.1"),
            ("fd00:ec2::254", 80, "fd00:ec2::254"),
            ("fe80::1", 80, "fe80::1"),
            ("::ffff:169.254.169.254", 80, "::ffff:169.254.169.254"),
            ("64:ff9b::169.254.169.254", 80, "64:ff9b::169.254.169.254"),
            ("64:ff9b:1:cafe::1", 80, "64:ff9b:1:cafe::1"),
            ("100::1", 80, "100::1"),
            ("2002:a9fe:a9fe::1", 80, "2002:a9fe:a9fe::1"),
            ("0.0.0.0", 80, "0.0.0.0"),
            ("::", 80, "::"),
            ("224.0.0.1", 80, "224.0.0.1"),
            ("255.255.255.255", 80, "255.255.255.255"),
        ];
        foreach (var (host, port, ip) in blocked)
            Assert.False(policy.EvaluateAddress(host, port, ip).Allowed, $"{host} -> {ip}");

        Assert.Equal(new ResolvedAddress("169.254.169.254", 4), EgressPolicy.ParseIpLiteral("2852039166"));
        Assert.Equal(new ResolvedAddress("169.254.169.254", 4), EgressPolicy.ParseIpLiteral("0xa9fea9fe"));
    }

    [Fact]
    public void EgressPolicyDistinguishesPublicLoopbackAndGrantedPrivate()
    {
        var policy = EgressPolicy.MakePolicy(new AttachmentPolicyOptions(
            ReservedLocalPorts: () => new HashSet<int> { 4096 }, AllowPrivateLan: false));
        bool Allowed(string name, int port, string ip) => policy.EvaluateAddress(name, port, ip).Allowed;

        Assert.True(Allowed("example.com", 443, "93.184.216.34"));
        Assert.True(Allowed("localhost", 5173, "::1"));
        Assert.True(Allowed("app.localhost", 24678, "127.0.0.1"));
        Assert.True(Allowed("app.localhost", 24678, "::ffff:127.0.0.1"));
        Assert.False(Allowed("localhost", 4096, "::1"));
        Assert.False(Allowed("localhost", 22, "127.0.0.1"));
        Assert.False(Allowed("127.0.0.1.evil.example", 3001, "127.0.0.1"));
        Assert.False(Allowed("preview.example", 5173, "127.0.0.1"));
        Assert.False(Allowed("dev.internal", 5173, "192.168.1.50"));

        policy.Grant("dev.internal", 5173, [24678]);
        Assert.True(Allowed("dev.internal", 5173, "192.168.1.50"));
        Assert.True(Allowed("dev.internal", 24678, "192.168.1.50"));
        Assert.False(Allowed("dev.internal", 9999, "192.168.1.50"));
        Assert.Throws<EgressDeniedError>(() => policy.Grant("169.254.169.254", 80));
        Assert.Throws<EgressDeniedError>(() => policy.Grant("localhost", 4096));
        Assert.Throws<EgressDeniedError>(() => policy.Grant("dev.internal", 22));
    }

    [Fact]
    public void EgressPolicyEnforcesDirectLoopbackOnlyForLocalhostDomain()
    {
        var policy = EgressPolicy.MakePolicy(new AttachmentPolicyOptions(AllowPrivateLan: true));
        policy.Grant("evil.localhost", 3001);
        foreach (var ip in new[] { "93.184.216.34", "192.168.1.50", "10.0.0.5", "64:ff9b::127.0.0.1", "2002:7f00:1::1" })
            Assert.False(policy.EvaluateAddress("evil.localhost", 3001, ip).Allowed, ip);
        Assert.True(policy.EvaluateAddress("evil.localhost", 3001, "127.0.0.1").Allowed);
        Assert.True(policy.EvaluateAddress("evil.localhost", 3001, "::1").Allowed);
    }

    [Fact]
    public void ParseHostsLoopbackEntriesRejectsTransitionNonstandardAndConflictingAliases()
    {
        var content = string.Join("\r\n",
            "\uFEFF# local dev hosts",
            "127.0.0.1\tapp.dev.example  ASSETS.DEV.EXAMPLE. # inline comment",
            "::1 v6.dev.example",
            "::ffff:127.0.0.1 mapped.dev.example",
            "127.0.0.1 conflicted.example",
            "93.184.216.34 conflicted.example",
            "127.0.0.1 metadata.google.internal",
            "192.168.1.50 lan.dev.example",
            "64:ff9b::127.0.0.1 nat64.example",
            "2002:7f00:1::1 sixtofour.example",
            "2130706433 decimal.example",
            "0x7f000001 hex.example",
            "127.1 shorthand.example",
            "::1%lo zoned.example");
        var parsed = EgressPolicy.ParseHostsLoopbackEntries(content);
        foreach (var name in new[] { "app.dev.example", "assets.dev.example", "v6.dev.example", "mapped.dev.example" })
            Assert.True(parsed.Contains(name), name);
        foreach (var name in new[]
                 {
                     "conflicted.example", "metadata.google.internal", "lan.dev.example",
                     "nat64.example", "sixtofour.example", "decimal.example", "hex.example",
                     "shorthand.example", "zoned.example",
                 })
            Assert.False(parsed.Contains(name), name);
    }

    [Fact]
    public async Task ResolveTargetEnforcesHostsLoopbackPinsAndProtectedPorts()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ocn-hosts", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var hostsPath = Path.Combine(dir, "hosts");
        File.WriteAllText(hostsPath,
            "127.0.0.1 app.dev.example assets.dev.example\n::1 v6.dev.example\n" +
            "127.0.0.1 conflicted.example\n93.184.216.34 conflicted.example\n");
        try
        {
            var policy = EgressPolicy.MakePolicy(new AttachmentPolicyOptions(
                ReservedLocalPorts: () => new HashSet<int> { 4096 },
                HostsFilePath: hostsPath,
                Resolve: (host, _) => Task.FromResult<IReadOnlyList<ResolvedAddress>>(
                    host == "v6.dev.example"
                        ? [new ResolvedAddress("::1", 6)]
                        : [new ResolvedAddress("127.0.0.1", 4)])));

            var resolved = await policy.ResolveTarget(new TunnelTarget("assets.dev.example", 3001));
            Assert.Equal([new ResolvedAddress("127.0.0.1", 4)], resolved);
            Assert.Equal([new ResolvedAddress("::1", 6)],
                await policy.ResolveTarget(new TunnelTarget("v6.dev.example", 3001)));

            await Assert.ThrowsAsync<EgressDeniedError>(
                () => policy.ResolveTarget(new TunnelTarget("assets.dev.example", 22)));
            await Assert.ThrowsAsync<EgressDeniedError>(
                () => policy.ResolveTarget(new TunnelTarget("assets.dev.example", 4096)));
            await Assert.ThrowsAsync<EgressDeniedError>(
                () => policy.ResolveTarget(new TunnelTarget("conflicted.example", 3001)));
            await Assert.ThrowsAsync<EgressDeniedError>(
                () => policy.ResolveTarget(new TunnelTarget("127.0.0.1.evil.example", 3001)));

            // Mixed address classes from DNS are refused to prevent dual-record smuggling.
            var mixedPolicy = EgressPolicy.MakePolicy(new AttachmentPolicyOptions(
                Resolve: (_, _) => Task.FromResult<IReadOnlyList<ResolvedAddress>>(
                    [new ResolvedAddress("93.184.216.34", 4), new ResolvedAddress("127.0.0.1", 4)])));
            await Assert.ThrowsAsync<EgressDeniedError>(
                () => mixedPolicy.ResolveTarget(new TunnelTarget("dual.example", 443)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task EgressPolicyRejectsDnsClassChangeViaStickyPins()
    {
        var current = "93.184.216.34";
        var policy = EgressPolicy.MakePolicy(new AttachmentPolicyOptions(
            Resolve: (_, _) => Task.FromResult<IReadOnlyList<ResolvedAddress>>(
                [new ResolvedAddress(current, 4)])));
        Assert.Single(await policy.ResolveTarget(new TunnelTarget("rebind.example", 443)));
        current = "127.0.0.1";
        await Assert.ThrowsAsync<EgressDeniedError>(
            () => policy.ResolveTarget(new TunnelTarget("rebind.example", 443)));
    }

    [Fact]
    public void StreamWireRoundTripsAllFrameTypes()
    {
        var token = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        StreamWire.Frame[] frames =
        [
            new StreamWire.OpenFrame(7, "example.com:443", 443, 65536),
            new StreamWire.OpenedFrame(7, 1024),
            new StreamWire.DataFrame(7, [0x00, 0xff, 0x42]),
            new StreamWire.WindowUpdateFrame(7, 4096),
            new StreamWire.FinFrame(7),
            new StreamWire.ResetFrame(7, StreamWire.ResetCode.PolicyDenied, "denied"),
            new StreamWire.PingFrame(token),
            new StreamWire.PongFrame(token),
            new StreamWire.GoAwayFrame(StreamWire.ResetCode.AttachmentClosed, "bye"),
        ];
        foreach (var frame in frames)
        {
            var raw = StreamWire.EncodeFrame(frame);
            Assert.Equal(StreamWire.StreamProtocolVersion, raw[0]);
            var decoded = StreamWire.DecodeFrame(raw);
            Assert.Equal(frame.GetType(), decoded.GetType());
            switch (decoded)
            {
                case StreamWire.DataFrame d:
                    Assert.Equal(((StreamWire.DataFrame)frame).Data, d.Data);
                    break;
                case StreamWire.PingFrame p:
                    Assert.Equal(((StreamWire.PingFrame)frame).Token, p.Token);
                    break;
                case StreamWire.PongFrame p:
                    Assert.Equal(((StreamWire.PongFrame)frame).Token, p.Token);
                    break;
                default:
                    Assert.Equal(frame, decoded);
                    break;
            }
        }
    }

    [Fact]
    public void StreamWireRejectsMalformedFrames()
    {
        Assert.Equal(10, StreamWire.FrameHeaderBytes);
        Assert.Throws<StreamWire.WireProtocolError>(() => StreamWire.DecodeFrame([1, 2, 3]));
        var badVersion = StreamWire.EncodeFrame(new StreamWire.FinFrame(1));
        badVersion[0] = 2;
        Assert.Throws<StreamWire.WireProtocolError>(() => StreamWire.DecodeFrame(badVersion));
        var badStream = StreamWire.EncodeFrame(new StreamWire.PingFrame(new byte[8]));
        badStream[2] = 1;
        Assert.Throws<StreamWire.WireProtocolError>(() => StreamWire.DecodeFrame(badStream));
        Assert.Throws<StreamWire.WireProtocolError>(
            () => StreamWire.EncodeFrame(new StreamWire.OpenFrame(1, "bad host!", 443, 100)));
        Assert.Throws<StreamWire.WireProtocolError>(
            () => StreamWire.EncodeFrame(new StreamWire.PingFrame(new byte[4])));
        Assert.Throws<StreamWire.WireProtocolError>(
            () => StreamWire.EncodeFrame(new StreamWire.DataFrame(1, [])));
    }

    [Fact]
    public void TunnelMachineCapsOpensReleasesFinishedTunnelsAndHandlesDisposal()
    {
        var state = BrowserTunnelMachine.Initial();
        for (var i = 1; i <= BrowserTunnelMachine.MaxTunnels; i++)
            state = BrowserTunnelMachine.Transition(state, new BrowserTunnelMachine.TunnelEvent("open.started", $"s{i}")).State;
        Assert.NotNull(BrowserTunnelMachine.OpenError(state));
        Assert.Empty(BrowserTunnelMachine.Transition(state,
            new BrowserTunnelMachine.TunnelEvent("open.started", "s65")).Effects);

        state = BrowserTunnelMachine.Transition(state, new BrowserTunnelMachine.TunnelEvent("open.connected", "s1")).State;
        Assert.True(BrowserTunnelMachine.IsOpen(state, "s1"));
        state = BrowserTunnelMachine.Transition(state, new BrowserTunnelMachine.TunnelEvent("read.started", "s1")).State;
        Assert.NotNull(BrowserTunnelMachine.ReadError(state, "s1"));
        state = BrowserTunnelMachine.Transition(state,
            new BrowserTunnelMachine.TunnelEvent("read.settled", "s1", Outcome: "eof")).State;
        state = BrowserTunnelMachine.Transition(state,
            new BrowserTunnelMachine.TunnelEvent("write.started", "s1")).State;
        state = BrowserTunnelMachine.Transition(state,
            new BrowserTunnelMachine.TunnelEvent("write.settled", "s1", Outcome: "ok", End: true)).State;
        // write.settled with readEnded + writeEnded evicts the tunnel
        Assert.False(BrowserTunnelMachine.IsOpen(state, "s1"));
        Assert.Null(BrowserTunnelMachine.OpenError(state));

        var disposed = BrowserTunnelMachine.Transition(state, new BrowserTunnelMachine.TunnelEvent("disposed"));
        Assert.Equal("Browser attachment is closed.", BrowserTunnelMachine.OpenError(disposed.State));
        var late = BrowserTunnelMachine.Transition(disposed.State,
            new BrowserTunnelMachine.TunnelEvent("open.connected", "s-late"));
        Assert.Single(late.Effects);
        Assert.Equal("destroy-socket", late.Effects[0].Type);
        Assert.Equal("s-late", late.Effects[0].Id);
    }

    [Fact]
    public void ProxyMachineShutsDownOnceAndTracksReadSide()
    {
        var state = BrowserProxyMachine.Initial();
        Assert.True(BrowserProxyMachine.Admits(state));
        var closed = BrowserProxyMachine.Transition(state, new BrowserProxyMachine.Event("close"));
        Assert.False(BrowserProxyMachine.Admits(closed.State));
        Assert.Equal(["shutdown"], closed.Effects);
        Assert.Empty(BrowserProxyMachine.Transition(closed.State, new BrowserProxyMachine.Event("close")).Effects);

        Assert.Equal("reading", BrowserProxyMachine.TransitionRead("idle", "pull"));
        Assert.Equal("reading", BrowserProxyMachine.TransitionRead("reading", "pull"));
        Assert.Equal("idle", BrowserProxyMachine.TransitionRead("reading", "chunk"));
        Assert.Equal("ended", BrowserProxyMachine.TransitionRead("reading", "eof"));
        Assert.Equal("destroyed", BrowserProxyMachine.TransitionRead("ended", "destroyed"));
        Assert.Equal("destroyed", BrowserProxyMachine.TransitionRead("destroyed", "pull"));
    }
}
