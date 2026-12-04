using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Xke.Bandwidth;

public sealed record IpStatistics(string Ip, long Conns, long Active, long BytesDown, long BytesUp,
    double DownBytesPerSec, double UpBytesPerSec, bool Healthy, double Share, bool Attached, string LastError);

public sealed class SourceCounter(IPAddress ip)
{
    public IPAddress Ip { get; } = ip;
    public long Connections, Active, Down, Up;
    public volatile bool Healthy = true;
    public volatile bool Attached = true;
    public string Error = "";
    private long _sampleDown, _sampleUp, _sampleTicks = Stopwatch.GetTimestamp();
    private double _downRate, _upRate;
    private readonly object _sampleLock = new();
    public IpStatistics Snapshot(long total)
    {
        lock (_sampleLock) {
            var now = Stopwatch.GetTimestamp(); var elapsed = (double)(now - _sampleTicks) / Stopwatch.Frequency;
            long down = Interlocked.Read(ref Down), up = Interlocked.Read(ref Up);
            if (elapsed >= 0.5) {
                _downRate = (down - _sampleDown) / elapsed; _upRate = (up - _sampleUp) / elapsed;
                _sampleDown = down; _sampleUp = up; _sampleTicks = now;
            }
            return new(Ip.ToString(), Interlocked.Read(ref Connections), Interlocked.Read(ref Active), down, up,
                _downRate, _upRate, Healthy && Attached, total == 0 ? 0 : (double)down / total, Attached, Volatile.Read(ref Error));
        }
    }
}

public interface IOutboundConnector
{
    Task<Stream> ConnectAsync(IPAddress destination, int port, IPAddress? source, int interfaceIndex, CancellationToken token);
}

public sealed class ConnectionPool(AggregationConfig config, Adapter adapter, IAddressResolver resolver, IOutboundConnector? connector = null)
{
    public SourceCounter[] Counters { get; } = config.Validate().Select(ip => new SourceCounter(ip) { Healthy = !config.HealthCheckEnabled }).ToArray();
    private readonly BypassRules _bypass = new(config.Bypass);
    private readonly HashSet<int> _proxyPorts = [AggregationConfig.ListenEndpoint(config.HttpListen).Port, AggregationConfig.ListenEndpoint(config.Socks5Listen).Port];
    private readonly object _weightLock = new();
    private readonly Dictionary<IPAddress, double> _currentWeights = [];
    private long _sequence = -1;
    public long BypassConnections;
    public long FallbackConnections;

    private SourceCounter SelectCandidate(SourceCounter[] candidates)
    {
        if (candidates.Length == 1) return candidates[0];
        switch (config.Strategy) {
            case "least-conn": {
                var offset = (int)((ulong)Interlocked.Increment(ref _sequence) % (uint)candidates.Length);
                var best = candidates[offset];
                var bestActive = Interlocked.Read(ref best.Active);
                for (int i = 1; i < candidates.Length; i++) {
                    var next = candidates[(offset + i) % candidates.Length];
                    var active = Interlocked.Read(ref next.Active);
                    if (active < bestActive) { best = next; bestActive = active; }
                }
                return best;
            }
            case "weighted": {
                lock (_weightLock) {
                    SourceCounter best = candidates[0];
                    double total = 0;
                    double bestWeight = double.NegativeInfinity;
                    foreach (var candidate in candidates) {
                        var effective = config.Weights.TryGetValue(candidate.Ip.ToString(), out var configured)
                            && double.IsFinite(configured) && configured > 0 ? configured : 1.0;
                        var nextWeight = (_currentWeights.GetValueOrDefault(candidate.Ip, 0.0)) + effective;
                        _currentWeights[candidate.Ip] = nextWeight;
                        total += effective;
                        if (nextWeight > bestWeight) { best = candidate; bestWeight = nextWeight; }
                    }
                    _currentWeights[best.Ip] -= total;
                    return best;
                }
            }
            case "random":
                return candidates[Random.Shared.Next(candidates.Length)];
            default:
                return candidates[(int)((ulong)Interlocked.Increment(ref _sequence) % (uint)candidates.Length)];
        }
    }

    public async Task<Stream> ConnectAsync(string host, int port, CancellationToken token)
    {
        if (port is < 1 or > 65535) throw new IOException("目标端口无效");
        bool bypass = _bypass.MatchHost(host);
        var addresses = await resolver.ResolveAsync(host, bypass, token).ConfigureAwait(false);
        // Do not allow a proxy request to recurse into either of our own listeners.
        addresses = addresses.Where(ip => !(IPAddress.IsLoopback(ip) && _proxyPorts.Contains(port))).ToArray();
        if (addresses.Length == 0) throw new IOException("不能连接组件自己的代理端口");
        if (addresses.Any(AggregationConfig.IsFake)) throw new IOException("解析结果含fake-IP");
        if (bypass || addresses.All(_bypass.MatchIp)) {
            Interlocked.Increment(ref BypassConnections);
            return await DialAnyAsync(addresses, port, null, token).ConfigureAwait(false);
        }
        // Keep mixed DNS answers on the bypass path when selecting a local address.
        addresses = addresses.Where(ip => !_bypass.MatchIp(ip)).ToArray();
        var candidates = Counters.Where(c => c.Healthy && c.Attached && (config.MaxConnsPerIp == 0 || Interlocked.Read(ref c.Active) < config.MaxConnsPerIp)).ToList();
        var maxTries = Math.Min(candidates.Count, 3);
        for (int attempt = 0; attempt < maxTries && candidates.Count > 0; attempt++) {
            var counter = SelectCandidate(candidates.ToArray());
            candidates.Remove(counter);
            if (config.MaxConnsPerIp > 0 && Interlocked.Increment(ref counter.Active) > config.MaxConnsPerIp) {
                Interlocked.Decrement(ref counter.Active);
                continue;
            }
            if (config.MaxConnsPerIp == 0) Interlocked.Increment(ref counter.Active);
            try {
                var stream = await DialAnyAsync(addresses, port, counter.Ip, token).ConfigureAwait(false);
                Interlocked.Increment(ref counter.Connections);
                return new MeteredStream(stream, counter);
            } catch (OperationCanceledException) { Interlocked.Decrement(ref counter.Active); throw; }
            catch (Exception ex) when (ex is IOException or SocketException) {
                Interlocked.Decrement(ref counter.Active);
                Volatile.Write(ref counter.Error, "出站连接失败：" + ex.GetType().Name);
            }
        }
        if (config.FallbackIp.Length == 0) throw new IOException("没有可用聚合连接，未启用默认路由回退");
        Interlocked.Increment(ref FallbackConnections);
        return await DialAnyAsync(addresses, port, IPAddress.Parse(config.FallbackIp), token).ConfigureAwait(false);
    }

    public Task<Stream> ProbeConnectionAsync(IPAddress source, string host, int port, CancellationToken token)
        => ProbeCoreAsync(source, host, port, token);
    private async Task<Stream> ProbeCoreAsync(IPAddress source, string host, int port, CancellationToken token)
    {
        var addresses = await resolver.ResolveAsync(host, false, token).ConfigureAwait(false);
        return await DialAnyAsync(addresses, port, source, token).ConfigureAwait(false);
    }

    private async Task<Stream> DialAnyAsync(IPAddress[] addresses, int port, IPAddress? source, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        Exception? last = null;
        foreach (var destination in addresses) {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try {
                if (connector is not null) {
                    socket.Dispose();
                    return await connector.ConnectAsync(destination, port, source, adapter.Index, deadline.Token).ConfigureAwait(false);
                }
                if (source is not null) {
                    if (OperatingSystem.IsWindows()) {
                        var bytes = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(bytes, adapter.Index);
                        socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31 /* IP_UNICAST_IF */, bytes);
                    }
                    socket.Bind(new IPEndPoint(source, 0));
                }
                await socket.ConnectAsync(new IPEndPoint(destination, port), deadline.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            } catch (OperationCanceledException) { socket.Dispose(); throw; }
            catch (Exception ex) when (ex is SocketException or IOException) { socket.Dispose(); last = ex; }
        }
        throw new IOException("无法连接目标", last);
    }
}

internal interface IHalfCloseStream { void ShutdownSend(); }

internal sealed class MeteredStream(Stream inner, SourceCounter counter) : Stream, IHalfCloseStream
{
    public void ShutdownSend() { if (inner is NetworkStream network) network.Socket.Shutdown(SocketShutdown.Send); }
    private int _disposed;
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) {
        int n = await inner.ReadAsync(buffer, token).ConfigureAwait(false); Interlocked.Add(ref counter.Down, n); return n;
    }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) {
        await inner.WriteAsync(buffer, token).ConfigureAwait(false); Interlocked.Add(ref counter.Up, buffer.Length);
    }
    public override int Read(byte[] buffer, int offset, int count) { int n = inner.Read(buffer, offset, count); Interlocked.Add(ref counter.Down, n); return n; }
    public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); Interlocked.Add(ref counter.Up, count); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) { if (disposing) inner.Dispose(); Interlocked.Decrement(ref counter.Active); }
        base.Dispose(disposing);
    }
    public override async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) { await inner.DisposeAsync().ConfigureAwait(false); Interlocked.Decrement(ref counter.Active); }
        GC.SuppressFinalize(this);
    }
}
