using System.Net;
using System.Net.Sockets;
using System.Text;
using Xke.Bandwidth;
using Xunit;

namespace Xke.Bandwidth.Tests;

public sealed class PoolTests
{
    [Fact] public async Task EveryConnectionUsesSelectedSourceAndInterface() {
        var c = new AggregationConfig { LocalIps = ["192.0.2.1", "192.0.2.2"], HealthCheckEnabled = false };
        var connector = new RecordingConnector();
        var pool = new ConnectionPool(c, TestAdapter(), new LiteralResolver(), connector);
        for (int i = 0; i < 4; i++) { await using var stream = await pool.ConnectAsync("203.0.113.1", 443, default); await stream.WriteAsync(new byte[10]); }
        Assert.Equal(new[] { "192.0.2.1", "192.0.2.2", "192.0.2.1", "192.0.2.2" }, connector.Sources);
        Assert.All(connector.Indices, i => Assert.Equal(7, i));
        Assert.All(pool.Counters, c => { Assert.Equal(2, c.Connections); Assert.Equal(0, c.Active); Assert.Equal(20, c.Up); });
    }
    [Fact] public async Task FailureNeverSilentlyUsesDefaultRoute() {
        var c = new AggregationConfig { LocalIps = ["192.0.2.1"], HealthCheckEnabled = false };
        var connector = new RecordingConnector { Fail = true };
        var pool = new ConnectionPool(c, TestAdapter(), new LiteralResolver(), connector);
        await Assert.ThrowsAsync<IOException>(() => pool.ConnectAsync("203.0.113.1", 443, default));
        Assert.Single(connector.Sources); Assert.Equal(0, pool.Counters[0].Active);
    }
    [Fact] public async Task ExplicitFallbackStillBindsTheSameInterface() {
        var c = new AggregationConfig { LocalIps = ["192.0.2.1"], FallbackIp = "192.0.2.2" };
        var connector = new RecordingConnector(); var pool = new ConnectionPool(c, TestAdapter(), new LiteralResolver(), connector);
        await using var stream = await pool.ConnectAsync("203.0.113.1", 443, default);
        Assert.Equal("192.0.2.2", Assert.Single(connector.Sources)); Assert.Equal(1, pool.FallbackConnections);
    }
    [Fact] public async Task LiteralLoopbackCannotRecurseIntoProxy() {
        var c = new AggregationConfig(); var connector = new RecordingConnector();
        var pool = new ConnectionPool(c, TestAdapter(), new LiteralResolver(), connector);
        await Assert.ThrowsAsync<IOException>(() => pool.ConnectAsync("127.0.0.1", 17890, default)); Assert.Empty(connector.Sources);
    }
    [Fact] public async Task FakeIpIsRejectedEvenAsALiteral() {
        using var resolver = new AddressResolver(new());
        await Assert.ThrowsAsync<IOException>(() => resolver.ResolveAsync("198.18.1.1", false, default));
    }
    [Fact] public async Task CapacityDoesNotFallThroughToUnboundSocket() {
        var c = new AggregationConfig { LocalIps = ["192.0.2.1"], HealthCheckEnabled = false, MaxConnsPerIp = 1 };
        var pool = new ConnectionPool(c, TestAdapter(), new LiteralResolver(), new RecordingConnector());
        await using var first = await pool.ConnectAsync("203.0.113.1", 443, default);
        await Assert.ThrowsAsync<IOException>(() => pool.ConnectAsync("203.0.113.1", 443, default));
    }
    [Fact] public async Task LeastConnSelectsChannelWithLowestActiveCount() {
        var c = new AggregationConfig { LocalIps = ["192.0.2.1", "192.0.2.2"], Strategy = "least-conn", HealthCheckEnabled = false };
        var connector = new RecordingConnector();
        var pool = new ConnectionPool(c, TestAdapter(), new LiteralResolver(), connector);
        await using var held = await pool.ConnectAsync("203.0.113.1", 443, default);
        {
            await using var second = await pool.ConnectAsync("203.0.113.1", 443, default);
            Assert.Equal("192.0.2.2", connector.Sources[1]);
        }
        // Round-robin would alternate back to .1, but least-conn keeps choosing idle .2 while held stays open.
        await using var third = await pool.ConnectAsync("203.0.113.1", 443, default);
        Assert.Equal(["192.0.2.1", "192.0.2.2", "192.0.2.2"], connector.Sources);
    }
    [Fact] public async Task WeightedSmoothlyDistributesByConfiguredWeight() {
        var c = new AggregationConfig {
            LocalIps = ["192.0.2.1", "192.0.2.2"], Strategy = "weighted", HealthCheckEnabled = false,
            Weights = new() { ["192.0.2.1"] = 3, ["192.0.2.2"] = 1 }
        };
        var connector = new RecordingConnector();
        var pool = new ConnectionPool(c, TestAdapter(), new LiteralResolver(), connector);
        for (int i = 0; i < 8; i++) { await using var _ = await pool.ConnectAsync("203.0.113.1", 443, default); }
        Assert.Equal(6, connector.Sources.Count(s => s == "192.0.2.1"));
        Assert.Equal(2, connector.Sources.Count(s => s == "192.0.2.2"));
    }
    [Fact] public async Task RandomUsesConfiguredHealthyCandidates() {
        var c = new AggregationConfig { LocalIps = ["192.0.2.1", "192.0.2.2"], Strategy = "random", HealthCheckEnabled = false };
        var connector = new RecordingConnector();
        var pool = new ConnectionPool(c, TestAdapter(), new LiteralResolver(), connector);
        for (int i = 0; i < 12; i++) { await using var _ = await pool.ConnectAsync("203.0.113.1", 443, default); }
        Assert.Equal(12, connector.Sources.Count);
        Assert.All(connector.Sources, s => Assert.Contains(s, new[] { "192.0.2.1", "192.0.2.2" }));
    }
    private static Adapter TestAdapter() => new("test", "test", "test", 7, true, false, ["192.0.2.1", "192.0.2.2"], "255.255.255.0", "");
    private sealed class LiteralResolver : IAddressResolver {
        public Task<IPAddress[]> ResolveAsync(string host, bool local, CancellationToken token) => Task.FromResult(new[] { IPAddress.Parse(host) });
    }
    private sealed class RecordingConnector : IOutboundConnector {
        public List<string?> Sources { get; } = []; public List<int> Indices { get; } = []; public bool Fail;
        public Task<Stream> ConnectAsync(IPAddress destination, int port, IPAddress? source, int index, CancellationToken token) {
            Sources.Add(source?.ToString()); Indices.Add(index); if (Fail) throw new IOException("synthetic"); return Task.FromResult<Stream>(new MemoryStream());
        }
    }
}

public sealed class ProxyTests
{
    [Fact] public async Task HttpGetForwardsOriginFormAndRemovesProxyCredentials() {
        using var origin = new TcpListener(IPAddress.Loopback, 0); origin.Start();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var originTask = Task.Run(async () => {
            using var client = await origin.AcceptTcpClientAsync(); var stream = client.GetStream();
            var header = await ReadHeader(stream);
            Assert.StartsWith("GET /hello?q=1 HTTP/1.1\r\n", header);
            Assert.DoesNotContain("Proxy-Authorization", header);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello"));
        });
        await using var f = new EngineFixture();
        using var proxy = await f.ConnectHttp(); var stream = proxy.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET http://127.0.0.1:{originPort}/hello?q=1 HTTP/1.1\r\nHost: invalid\r\nProxy-Authorization: secret\r\n\r\n"));
        using var data = new MemoryStream(); await stream.CopyToAsync(data).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.EndsWith("hello", Encoding.ASCII.GetString(data.ToArray())); await originTask.WaitAsync(TimeSpan.FromSeconds(5));
    }
    [Fact] public async Task ConnectPreservesBufferedPayloadAndHalfCloseResponse() {
        using var origin = new TcpListener(IPAddress.Loopback, 0); origin.Start();
        var port = ((IPEndPoint)origin.LocalEndpoint).Port;
        var server = Task.Run(async () => {
            using var client = await origin.AcceptTcpClientAsync(); var stream = client.GetStream();
            using var received = new MemoryStream(); await stream.CopyToAsync(received);
            Assert.Equal("request", Encoding.ASCII.GetString(received.ToArray()));
            await stream.WriteAsync(Encoding.ASCII.GetBytes("response"));
        });
        await using var f = new EngineFixture(); using var proxy = await f.ConnectHttp(); var stream = proxy.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{port} HTTP/1.1\r\nHost: local\r\n\r\nrequest"));
        Assert.StartsWith("HTTP/1.1 200", await ReadHeader(stream));
        proxy.Client.Shutdown(SocketShutdown.Send);
        using var response = new MemoryStream(); await stream.CopyToAsync(response).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("response", Encoding.ASCII.GetString(response.ToArray())); await server.WaitAsync(TimeSpan.FromSeconds(5));
    }
    [Fact] public async Task SocksConnectRelaysAndUnsupportedUdpIsExplicit() {
        using var origin = new TcpListener(IPAddress.Loopback, 0); origin.Start(); var port = ((IPEndPoint)origin.LocalEndpoint).Port;
        var server = Task.Run(async () => { using var c = await origin.AcceptTcpClientAsync(); var b = new byte[4]; await c.GetStream().ReadExactlyAsync(b); await c.GetStream().WriteAsync(b); });
        await using var f = new EngineFixture(); using var client = await f.ConnectSocks(); var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 }); var reply = new byte[2]; await stream.ReadExactlyAsync(reply); Assert.Equal(new byte[] { 5, 0 }, reply);
        await stream.WriteAsync(new byte[] { 5, 1, 0, 1, 127, 0, 0, 1, (byte)(port >> 8), (byte)(port & 255) });
        var connected = new byte[10]; await stream.ReadExactlyAsync(connected); Assert.Equal(0, connected[1]);
        await stream.WriteAsync(new byte[] { 1, 2, 3, 4 }); var echoed = new byte[4]; await stream.ReadExactlyAsync(echoed); Assert.Equal(new byte[] { 1, 2, 3, 4 }, echoed);
        await server.WaitAsync(TimeSpan.FromSeconds(5));
        using var udp = await f.ConnectSocks(); await udp.GetStream().WriteAsync(new byte[] { 5, 1, 0 }); await udp.GetStream().ReadExactlyAsync(reply);
        await udp.GetStream().WriteAsync(new byte[] { 5, 3, 0, 1 }); await udp.GetStream().ReadExactlyAsync(connected); Assert.Equal(7, connected[1]);
    }
    [Fact] public async Task SmugglingFramingIsRejectedWithoutContactingOrigin() {
        await using var f = new EngineFixture(); using var client = await f.ConnectHttp();
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes("POST http://127.0.0.1:1/ HTTP/1.1\r\nContent-Length: 1\r\nTransfer-Encoding: chunked\r\n\r\n"));
        var one = new byte[1]; Assert.Equal(0, await client.GetStream().ReadAsync(one).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HttpPostHasBoundedBodyAndWaitsForResponse(bool chunked) {
        using var origin = new TcpListener(IPAddress.Loopback, 0); origin.Start(); var port = ((IPEndPoint)origin.LocalEndpoint).Port;
        var server = Task.Run(async () => {
            using var c = await origin.AcceptTcpClientAsync(); var stream = c.GetStream(); await ReadHeader(stream);
            var expected = chunked ? "4\r\ndata\r\n0\r\n\r\n" : "data";
            var bytes = new byte[Encoding.ASCII.GetByteCount(expected)]; await stream.ReadExactlyAsync(bytes);
            Assert.Equal(expected, Encoding.ASCII.GetString(bytes));
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK"));
        });
        await using var f = new EngineFixture(); using var client = await f.ConnectHttp();
        var framing = chunked ? "Transfer-Encoding: chunked\r\n" : "Content-Length: 4\r\n";
        var body = chunked ? "4\r\ndata\r\n0\r\n\r\n" : "data";
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"POST http://127.0.0.1:{port}/ HTTP/1.1\r\nHost: local\r\n{framing}\r\n{body}"));
        using var response = new MemoryStream(); await client.GetStream().CopyToAsync(response).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.EndsWith("OK", Encoding.ASCII.GetString(response.ToArray())); await server.WaitAsync(TimeSpan.FromSeconds(5));
    }
    [Fact] public async Task StopClosesPendingHandshakesAndReleasesPorts() {
        var f = new EngineFixture(); using var client = await f.ConnectHttp(); await client.GetStream().WriteAsync(new byte[] { 5 });
        await f.DisposeAsync(); using var again = new TcpListener(IPAddress.Loopback, f.HttpPort); again.Start();
    }
    [Fact] public async Task ConnectionPoolFailsOverToNextHealthySourceIp() {
        var config = new AggregationConfig { LocalIps = ["192.0.2.10", "192.0.2.11"], HealthCheckEnabled = false };
        var adapter = new Adapter("a", "WLAN", "Wi-Fi", 1, true, false, ["192.0.2.10", "192.0.2.11"], "255.255.255.0", "192.0.2.1");
        using var resolver = new AddressResolver(config);
        var tried = new List<IPAddress?>();
        var connector = new FailFirstConnector(tried);
        var pool = new ConnectionPool(config, adapter, resolver, connector);
        await using var stream = await pool.ConnectAsync("198.51.100.1", 443, CancellationToken.None);
        Assert.Equal(2, tried.Count);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), tried[0]);
        Assert.Equal(IPAddress.Parse("192.0.2.11"), tried[1]);
    }
    private sealed class FailFirstConnector(List<IPAddress?> tried) : IOutboundConnector {
        public Task<Stream> ConnectAsync(IPAddress destination, int port, IPAddress? source, int interfaceIndex, CancellationToken token) {
            tried.Add(source);
            if (tried.Count == 1) throw new SocketException((int)SocketError.TimedOut);
            return Task.FromResult<Stream>(new MemoryStream());
        }
    }
    private static async Task<string> ReadHeader(Stream stream) {
        var bytes = new List<byte>(); var one = new byte[1];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (bytes.Count < 32768) { await stream.ReadExactlyAsync(one, timeout.Token); bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4..].SequenceEqual(new byte[] {13,10,13,10})) return Encoding.ASCII.GetString(bytes.ToArray()); }
        throw new IOException("header too large");
    }
    private sealed class EngineFixture : IAsyncDisposable {
        public int HttpPort { get; } = FreePort(); private int SocksPort { get; } = FreePort();
        private readonly ProxyEngine _engine; private readonly AddressResolver _resolver;
        public EngineFixture() {
            var config = new AggregationConfig { HttpListen = "127.0.0.1:" + HttpPort, Socks5Listen = "127.0.0.1:" + SocksPort, HealthCheckEnabled = false };
            _resolver = new(config); var adapter = new Adapter("test", "test", "test", 0, true, false, [], "", "");
            _engine = new(config, new(config, adapter, _resolver)); _engine.Start();
        }
        public async Task<TcpClient> ConnectHttp() { var c = new TcpClient(); await c.ConnectAsync(IPAddress.Loopback, HttpPort); return c; }
        public async Task<TcpClient> ConnectSocks() { var c = new TcpClient(); await c.ConnectAsync(IPAddress.Loopback, SocksPort); return c; }
        public async ValueTask DisposeAsync() { await _engine.DisposeAsync(); _resolver.Dispose(); }
        private static int FreePort() { using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
    }
}
