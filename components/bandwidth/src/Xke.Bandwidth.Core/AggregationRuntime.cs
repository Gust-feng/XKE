using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Text;

namespace Xke.Bandwidth;

public sealed record ProbeResult(string Ip, bool Attached, bool Ok, double? RttMs, string Error);

public static class Probes
{
    public static async Task<ProbeResult> CheckAsync(ConnectionPool pool, SourceCounter counter, AggregationConfig config, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        try {
            if (!counter.Attached) throw new IOException("源地址已离开所选网卡");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(config.HealthCheckTimeoutSeconds));
            var uri = AggregationConfig.HttpsUri(config.HealthCheckUrl);
            await using var stream = await pool.ProbeConnectionAsync(counter.Ip, uri.Host, uri.Port, deadline.Token).ConfigureAwait(false);
            await using var tls = new SslStream(stream, leaveInnerStreamOpen: false);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.Host }, deadline.Token).ConfigureAwait(false);
            var request = Encoding.ASCII.GetBytes("GET " + uri.PathAndQuery + " HTTP/1.1\r\nHost: " + uri.Authority + "\r\nConnection: close\r\n\r\n");
            await tls.WriteAsync(request, deadline.Token).ConfigureAwait(false);
            var b = new byte[1]; var line = new List<byte>();
            while (line.Count < 1024) {
                await tls.ReadExactlyAsync(b, deadline.Token).ConfigureAwait(false); line.Add(b[0]);
                if (b[0] == 10) break;
            }
            var parts = Encoding.ASCII.GetString(line.ToArray()).Trim().Split(' ');
            if (parts.Length < 2 || !parts[0].StartsWith("HTTP/1.", StringComparison.Ordinal)
                || !int.TryParse(parts[1], out var code) || code is < 200 or >= 300)
                throw new IOException("探测目标未返回成功HTTP状态");
            counter.Healthy = true; Volatile.Write(ref counter.Error, "");
            return new(counter.Ip.ToString(), true, true, watch.Elapsed.TotalMilliseconds, "");
        } catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException
            or OperationCanceledException or HttpRequestException or System.Text.Json.JsonException or FormatException or InvalidOperationException) {
            var error = "源地址HTTPS检查失败：" + ex.GetType().Name;
            counter.Healthy = false; Volatile.Write(ref counter.Error, error);
            return new(counter.Ip.ToString(), counter.Attached, false, null, error);
        }
    }
}

public sealed record AggregationState(bool Supported, string State, bool Running, string InterfaceName, string FallbackIp,
    string Socks5Listen, string HttpListen, string Strategy, bool SystemProxyEnabled, bool Elevated, double UptimeSeconds,
    long TotalConns, long ActiveConns, long BytesDown, long BytesUp, double DownBytesPerSec, double UpBytesPerSec,
    int HealthyIps, int ConfiguredIps, string[] MissingIps, IpStatistics[] PerIp, string Message,
    long BypassConns = 0, long FallbackConns = 0, bool UdpSupported = false);

public sealed class AggregationRuntime : IAsyncDisposable
{
    private readonly StateFiles _files;
    private readonly Func<Adapter[]>? _inspect;
    private readonly TimeSpan? _monitorInterval;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SystemProxyLease _lease;
    private AggregationConfig _config;
    private AddressResolver? _resolver;
    private ConnectionPool? _pool;
    private ProxyEngine? _engine;
    private Adapter? _adapter;
    private CancellationTokenSource? _healthStop;
    private Task? _health;
    private long _started;
    private string _message = "";

    public AggregationRuntime(StateFiles files, ISystemProxy platform, Func<Adapter[]>? inspect = null, TimeSpan? monitorInterval = null)
    {
        _files = files;
        _inspect = inspect;
        _monitorInterval = monitorInterval;
        _lease = new(files, platform);
        _config = NormalizeConfig(files.Read<AggregationConfig>("config.json") ?? new());
        TryRecoverStaleProxyOnStartup();
    }

    private StateFiles files => _files;
    private Func<Adapter[]>? inspect => _inspect;
    private TimeSpan? monitorInterval => _monitorInterval;

    private void TryRecoverStaleProxyOnStartup()
    {
        if (!_lease.HasPendingRecovery) return;
        try {
            if (!_lease.Restore()) _message = "上次系统代理尚未还原";
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            _message = "上次系统代理尚未还原：" + ex.Message;
        }
    }

    private static AggregationConfig NormalizeConfig(AggregationConfig config)
        => string.Equals(config.HealthCheckUrl.Trim(), AggregationConfig.LegacyBrokenHealthCheckUrl, StringComparison.OrdinalIgnoreCase)
            ? config with { HealthCheckUrl = AggregationConfig.DefaultHealthCheckUrl }
            : config;

    public AggregationConfig Config => _config;
    public object ConfigBundle()
    {
        var interfaces = (inspect ?? Adapters.Inspect)();
        var liveIps = interfaces.SelectMany(a => a.Ipv4).ToHashSet(StringComparer.Ordinal);
        string[] managed = Array.Empty<string>();
        string[] pending = Array.Empty<string>();
        if (OperatingSystem.IsWindows()) {
            var entries = files.Read<ManagedAddress[]>("managed-addresses.json") ?? [];
            if (entries.Length > 0) {
                var active = entries.Where(a => liveIps.Contains(a.Ip)).ToArray();
                if (active.Length != entries.Length) {
                    try {
                        using var addressLock = files.AcquireAddressLease();
                        var current = files.Read<ManagedAddress[]>("managed-addresses.json") ?? [];
                        var pruned = current.Where(a => liveIps.Contains(a.Ip)).ToArray();
                        if (pruned.Length != current.Length) files.Write("managed-addresses.json", pruned);
                        entries = pruned;
                    } catch (IOException) { entries = active; }
                }
                managed = entries.Select(a => a.Ip).Distinct(StringComparer.Ordinal).ToArray();
                pending = entries.Where(a => a.Phase == "pending").Select(a => a.Ip).Distinct(StringComparer.Ordinal).ToArray();
            }
        }
        var selected = _adapter ?? (_config.InterfaceName.Length > 0
            ? interfaces.FirstOrDefault(a => a.Id == _config.InterfaceName || a.Name == _config.InterfaceName)
            : null);
        var protectedIps = selected is null
            ? Array.Empty<string>()
            : selected.Ipv4.Except(managed, StringComparer.Ordinal).ToArray();
        return new
        {
            config = _config,
            interfaces,
            managed_ips = managed,
            pending_ips = pending,
            protected_ips = protectedIps,
            elevated = OperatingSystem.IsWindows() && new WindowsAddressPlatform().CanModify,
            address_management_supported = OperatingSystem.IsWindows(),
        };
    }
    public async Task<object> CheckAsync(CancellationToken token, string? interfaceName = null, string[]? ips = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try {
            var candidate = NormalizeConfig(_config with { InterfaceName = interfaceName ?? _config.InterfaceName,
                LocalIps = ips ?? _config.LocalIps });
            if (candidate.Validate().Length == 0) throw new InvalidOperationException("请先配置源 IP");
            var adapter = Adapters.Select(candidate, (inspect ?? Adapters.Inspect)());
            using var resolver = new AddressResolver(candidate);
            var pool = new ConnectionPool(candidate, adapter, resolver);
            var items = await Task.WhenAll(pool.Counters.Select(c => Probes.CheckAsync(pool, c, candidate, token))).ConfigureAwait(false);
            var okCount = items.Count(i => i.Ok);
            return new { ok = items.All(i => i.Ok), interface_name = adapter.Name, gateway = adapter.Gateway,
                gateway_ok = false, gateway_rtt_ms = (double?)null, gateway_error = "",
                target = candidate.HealthCheckUrl, items,
                message = okCount == items.Length ? $"全部 {okCount} 个源 IP 可用" : $"{okCount}/{items.Length} 个源 IP 可用" };
        } finally { _gate.Release(); }
    }
    public async Task SaveAsync(AggregationConfig config, CancellationToken token)
    {
        config = NormalizeConfig(config);
        config.Validate(); await _gate.WaitAsync(token).ConfigureAwait(false);
        try {
            if (_engine is not null) throw new InvalidOperationException("请先停止聚合再保存配置");
            files.Write("config.json", config); Volatile.Write(ref _config, config);
        } finally { _gate.Release(); }
    }
    public AggregationState Snapshot()
    {
        var pool = _pool; var config = _config;
        var total = pool?.Counters.Sum(c => Interlocked.Read(ref c.Down)) ?? 0;
        var stats = pool?.Counters.Select(c => c.Snapshot(total)).ToArray() ?? [];
        var running = _engine is not null;
        var failed = running && (_engine?.IsListening != true || _health?.IsFaulted == true);
        var configured = config.Validate();
        var missing = pool is not null
            ? pool.Counters.Where(c => !c.Attached).Select(c => c.Ip.ToString()).ToArray()
            : ComputeMissingIps(config, configured);
        var state = failed ? "error" : running ? "running" : configured.Length == 0 ? "unconfigured" : missing.Length > 0 ? "ips_missing" : "stopped";
        var elevated = OperatingSystem.IsWindows() && new WindowsAddressPlatform().CanModify;
        return new(true, state, running,
            _adapter?.Name ?? config.InterfaceName, config.FallbackIp, config.Socks5Listen, config.HttpListen, config.Strategy,
            _lease.Owned, elevated, running ? Stopwatch.GetElapsedTime(_started).TotalSeconds : 0,
            stats.Sum(s => s.Conns), stats.Sum(s => s.Active), stats.Sum(s => s.BytesDown), stats.Sum(s => s.BytesUp),
            stats.Sum(s => s.DownBytesPerSec), stats.Sum(s => s.UpBytesPerSec), stats.Count(s => s.Healthy), configured.Length,
            missing, stats, _message, pool is null ? 0 : Interlocked.Read(ref pool.BypassConnections), pool is null ? 0 : Interlocked.Read(ref pool.FallbackConnections));
    }
    private string[] ComputeMissingIps(AggregationConfig config, IPAddress[] configured)
    {
        if (configured.Length == 0) return [];
        try {
            var adapters = (inspect ?? Adapters.Inspect)();
            var choices = adapters.Where(a => a.Up && a.Index > 0 && !a.IsVirtual && (config.InterfaceName.Length == 0
                ? configured.All(ip => a.Ipv4.Contains(ip.ToString()))
                : a.Id == config.InterfaceName || a.Name == config.InterfaceName)).ToArray();
            if (choices.Length != 1) return configured.Select(ip => ip.ToString()).ToArray();
            var selected = choices[0];
            return configured.Select(ip => ip.ToString()).Where(ip => !selected.Ipv4.Contains(ip)).ToArray();
        } catch {
            return [];
        }
    }
    public async Task StartAsync(bool replaceProxy, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try {
            if (_engine is not null) return;
            if (_lease.HasPendingRecovery && !_lease.Restore()) throw new InvalidOperationException("上次系统代理尚未还原");
            if (_config.Validate().Length == 0) throw new InvalidOperationException("请先配置源 IP");
            _adapter = Adapters.Select(_config, (inspect ?? Adapters.Inspect)());
            _resolver = new(_config); _pool = new(_config, _adapter, _resolver);
            try {
                if (_config.HealthCheckEnabled) {
                    var checks = await Task.WhenAll(_pool.Counters.Select(c => Probes.CheckAsync(_pool, c, _config, token))).ConfigureAwait(false);
                    if (!checks.Any(c => c.Ok)) throw new IOException("源 IP 均无法连通，未能开启");
                }
                var engine = new ProxyEngine(_config, _pool);
                try {
                    engine.Start(); _engine = engine; _started = Stopwatch.GetTimestamp();
                    if (_config.SystemProxyEnabled) _lease.Enable(_config.HttpListen, replaceProxy);
                } catch {
                    try {
                        if (!_lease.Restore()) throw new IOException("恢复未完成");
                    } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                        _message = "代理恢复未完成，保留转发；请重试停止或recover";
                        throw new IOException(_message, ex);
                    }
                    await engine.DisposeAsync().ConfigureAwait(false); _engine = null; throw;
                }
                _message = _config.HealthCheckEnabled ? "" : "健康检查已关闭；源地址是否可用尚未验证";
                _healthStop = new(); _health = HealthLoopAsync(_healthStop.Token);
            } catch {
                if (_engine is null) { _resolver.Dispose(); _resolver = null; _pool = null; }
                throw;
            }
        } finally { _gate.Release(); }
    }
    private async Task HealthLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(monitorInterval ?? TimeSpan.FromSeconds(5));
        var nextProbe = Stopwatch.GetTimestamp();
        try { while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) {
            if (_engine?.IsListening != true) {
                _message = "代理监听异常，请停止后重启";
                await _gate.WaitAsync(token).ConfigureAwait(false);
                try { if (!_lease.Restore()) _message += "；系统代理恢复未完成"; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _message += "；系统代理恢复失败，保留记录供重试"; }
                finally { _gate.Release(); }
                foreach (var c in _pool!.Counters) c.Healthy = false;
                continue;
            }
            Adapter? current;
            try { current = (inspect ?? Adapters.Inspect)().SingleOrDefault(a => a.Id == _adapter!.Id && a.Index == _adapter.Index && a.Up); }
            catch (Exception ex) when (ex is System.Net.NetworkInformation.NetworkInformationException or IOException or InvalidOperationException) {
                current = null; _message = "读取网卡状态失败，暂停源地址直到下一次检查";
            }
            foreach (var counter in _pool!.Counters) {
                counter.Attached = current?.Ipv4.Contains(counter.Ip.ToString()) == true;
                if (!counter.Attached) { counter.Healthy = false; Volatile.Write(ref counter.Error, "源地址已离开所选网卡"); }
                else if (!_config.HealthCheckEnabled) counter.Healthy = true;
            }
            if (_config.HealthCheckEnabled && Stopwatch.GetTimestamp() >= nextProbe) {
                await Task.WhenAll(_pool.Counters.Select(c => Probes.CheckAsync(_pool, c, _config, token))).ConfigureAwait(false);
                nextProbe = Stopwatch.GetTimestamp() + _config.HealthCheckIntervalSeconds * Stopwatch.Frequency;
            }
        } } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    public async Task SetSystemProxyAsync(bool enabled, bool replaceExisting, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try {
            if (enabled) {
                if (_engine?.IsListening != true) throw new InvalidOperationException("代理未就绪，不能接管系统代理");
                if (!_lease.Owned) _lease.Enable(_config.HttpListen, replaceExisting);
            } else if (!_lease.Restore()) throw new IOException("系统代理恢复未完成，请重试");
        } finally { _gate.Release(); }
    }
    public async Task StopAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try {
            // Keep the engine alive if restoration fails, so the OS is never knowingly left on a dead port.
            if (!_lease.Restore()) throw new IOException("系统代理恢复未完成，转发仍保留，请重试停止");
            if (_healthStop is not null) await _healthStop.CancelAsync().ConfigureAwait(false);
            if (_health is not null) {
                try { await _health.ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { _message = "后台检查已异常停止，正在清理转发"; }
            }
            if (_engine is not null) await _engine.DisposeAsync().ConfigureAwait(false);
            _engine = null; _healthStop?.Dispose(); _healthStop = null; _health = null;
            _resolver?.Dispose(); _resolver = null; _pool = null; _message = "";
        } finally { _gate.Release(); }
    }
    public async ValueTask DisposeAsync() { await StopAsync(CancellationToken.None).ConfigureAwait(false); _gate.Dispose(); }
}
