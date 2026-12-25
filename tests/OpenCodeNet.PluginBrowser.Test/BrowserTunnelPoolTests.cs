using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace OpenCodeNet.PluginBrowser.Test;

public class BrowserTunnelPoolTests
{
    private static async Task<TcpListener> StartEchoServerAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                var buffer = new byte[4096];
                int read;
                while ((read = await stream.ReadAsync(buffer)) > 0)
                    await stream.WriteAsync(buffer.AsMemory(0, read));
                client.Client.Shutdown(SocketShutdown.Send);
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        });
        return listener;
    }

    private static TunnelTarget Target(TcpListener listener)
        => new("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);

    [Fact]
    public async Task OpenWriteHalfCloseAndReadEchoUntilEof()
    {
        using var listener = await StartEchoServerAsync();
        using var pool = new BrowserTunnelPool();
        var id = await pool.OpenAsync(Target(listener));
        Assert.True(BrowserTunnelMachine.IsOpen(pool.State, id));
        Assert.Equal(1, pool.ActiveTunnels);

        var payload = Encoding.UTF8.GetBytes("hmr-ping");
        await pool.WriteAsync(id, payload, end: true);

        var received = new List<byte>();
        bool eof;
        do
        {
            var (data, isEof) = await pool.ReadAsync(id);
            received.AddRange(data);
            eof = isEof;
        } while (!eof);

        Assert.Equal("hmr-ping", Encoding.UTF8.GetString(received.ToArray()));
        Assert.Equal(0, pool.ActiveTunnels);
    }

    [Fact]
    public async Task CloseEvictsTunnelAndRejectsFurtherReads()
    {
        using var listener = await StartEchoServerAsync();
        using var pool = new BrowserTunnelPool();
        var id = await pool.OpenAsync(Target(listener));

        pool.Close(id);
        Assert.Equal(0, pool.ActiveTunnels);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.ReadAsync(id));
    }

    [Fact]
    public async Task DisposeRejectsNewOpens()
    {
        using var listener = await StartEchoServerAsync();
        var pool = new BrowserTunnelPool();
        var id = await pool.OpenAsync(Target(listener));
        pool.Dispose();

        Assert.IsType<BrowserTunnelMachine.DisposedState>(pool.State);
        Assert.Equal(0, pool.ActiveTunnels);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.OpenAsync(Target(listener)));
    }

    [Fact]
    public async Task OpenEnforcesMaxTunnelsCap()
    {
        var pending = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pool = new BrowserTunnelPool(connector: (_, _) => pending.Task);
        var target = new TunnelTarget("127.0.0.1", 10001);

        var opens = new List<Task<string>>();
        for (var i = 0; i < BrowserTunnelMachine.MaxTunnels; i++)
            opens.Add(pool.OpenAsync(target));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => pool.OpenAsync(target));
        Assert.Contains("64-connection limit", ex.Message);

        pending.SetException(new IOException("boom"));
        foreach (var open in opens) await Assert.ThrowsAsync<IOException>(() => open);
    }

    [Fact]
    public async Task FailedOpenEvictsAndAllowsRetry()
    {
        var attempts = 0;
        using var listener = await StartEchoServerAsync();
        using var pool = new BrowserTunnelPool(connector: (target, ct) =>
        {
            if (++attempts == 1) throw new IOException("transient");
            return Task.FromResult(new TcpClient(target.Host, target.Port));
        });

        await Assert.ThrowsAsync<IOException>(() => pool.OpenAsync(Target(listener)));
        Assert.Equal(0, pool.ActiveTunnels);
        var id = await pool.OpenAsync(Target(listener));
        Assert.True(BrowserTunnelMachine.IsOpen(pool.State, id));
    }
}
