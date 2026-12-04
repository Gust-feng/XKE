using System.Net;
using System.Net.Sockets;
using Xke.Bandwidth;
using Xunit;

namespace Xke.Bandwidth.Tests;

public sealed class RuntimeTests
{
    [Fact] public async Task UnconfiguredStartMakesNoProxyChanges() {
        using var f = new Fixture(); await using var runtime = f.Runtime();
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StartAsync(false, default));
        Assert.False(runtime.Snapshot().Running); Assert.Equal(0, f.Proxy.Writes);
    }
    [Fact] public async Task ApplicationModeStartsAndStopsWithoutProxyChanges() {
        using var f = new Fixture(); await using var runtime = f.Runtime();
        await runtime.SaveAsync(Config(), default); await runtime.StartAsync(false, default);
        Assert.True(runtime.Snapshot().Running); Assert.False(runtime.Snapshot().SystemProxyEnabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SaveAsync(Config(), default));
        await runtime.StopAsync(default); Assert.False(runtime.Snapshot().Running); Assert.Equal(0, f.Proxy.Writes);
    }
    [Fact] public async Task GlobalModeRestoresProxyAndRefusesUnconfirmedConflict() {
        using var f = new Fixture(); f.Proxy.Values = new(1, "other:8888", null, null);
        await using var runtime = f.Runtime(); await runtime.SaveAsync(Config() with { SystemProxyEnabled = true }, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StartAsync(false, default));
        Assert.False(runtime.Snapshot().Running); Assert.Equal(0, f.Proxy.Writes);
        await runtime.StartAsync(true, default); Assert.True(runtime.Snapshot().SystemProxyEnabled);
        await runtime.StopAsync(default); Assert.Equal("other:8888", f.Proxy.Values.Server);
    }
    [Fact] public async Task ListenerConflictNeverChangesProxy() {
        using var f = new Fixture(); using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var config = Config() with { HttpListen = "127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port, SystemProxyEnabled = true };
        await using var runtime = f.Runtime(); await runtime.SaveAsync(config, default);
        await Assert.ThrowsAsync<SocketException>(() => runtime.StartAsync(false, default)); Assert.Equal(0, f.Proxy.Writes);
    }
    [Fact] public async Task StopFailureRetainsForwardingAndJournalUntilRetry() {
        using var f = new Fixture(); await using var runtime = f.Runtime();
        await runtime.SaveAsync(Config() with { SystemProxyEnabled = true }, default); await runtime.StartAsync(false, default);
        f.Proxy.Fail = true;
        await Assert.ThrowsAsync<IOException>(() => runtime.StopAsync(default)); Assert.True(runtime.Snapshot().Running);
        Assert.NotNull(f.Files.Read<ProxyRecovery>("proxy-recovery.json"));
        f.Proxy.Fail = false; await runtime.StopAsync(default); Assert.False(runtime.Snapshot().Running);
    }
    [Fact] public async Task MonitorFailureCannotPreventStoppingTheProxy() {
        using var f = new Fixture(); var adapter = new Adapter("synthetic", "synthetic", "synthetic", 7, true, false, ["192.0.2.1"], "255.255.255.0", "");
        var reads = 0;
        await using var runtime = new AggregationRuntime(f.Files, f.Proxy, () => ++reads == 1 ? [adapter] : throw new Exception("synthetic monitor fault"), TimeSpan.FromMilliseconds(10));
        await runtime.SaveAsync(Config(), default); await runtime.StartAsync(false, default);
        for (int i = 0; i < 100 && runtime.Snapshot().State != "error"; i++) await Task.Delay(10);
        Assert.Equal("error", runtime.Snapshot().State);
        await runtime.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(runtime.Snapshot().Running);
    }
    [Fact] public async Task AdapterReadFailureIsRetriedAndDoesNotLeaveHealthySources() {
        using var f = new Fixture(); var adapter = new Adapter("synthetic", "synthetic", "synthetic", 7, true, false, ["192.0.2.1"], "255.255.255.0", "");
        var fail = false;
        await using var runtime = new AggregationRuntime(f.Files, f.Proxy, () => fail ? throw new IOException("synthetic") : [adapter], TimeSpan.FromMilliseconds(10));
        await runtime.SaveAsync(Config(), default); await runtime.StartAsync(false, default); fail = true;
        for (int i = 0; i < 100 && runtime.Snapshot().MissingIps.Length == 0; i++) await Task.Delay(10);
        Assert.Single(runtime.Snapshot().MissingIps); Assert.Equal(0, runtime.Snapshot().HealthyIps);
        fail = false;
        for (int i = 0; i < 100 && runtime.Snapshot().HealthyIps == 0; i++) await Task.Delay(10);
        Assert.Equal(1, runtime.Snapshot().HealthyIps);
    }
    [Fact] public async Task DetachedSourcesAreReportedAsDetachedRatherThanHealthyFailures() {
        var config = Config(); var counter = new SourceCounter(IPAddress.Parse("192.0.2.1")) { Attached = false };
        using var resolver = new AddressResolver(config);
        var adapter = new Adapter("synthetic", "synthetic", "synthetic", 7, true, false, ["192.0.2.1"], "", "");
        var result = await Probes.CheckAsync(new ConnectionPool(config, adapter, resolver), counter, config, default);
        Assert.False(result.Attached); Assert.False(result.Ok); Assert.False(counter.Healthy);
    }
    [Fact] public async Task SystemProxySwitchRequiresLiveEngineAndCanBeDisabledWithoutStoppingIt() {
        using var f = new Fixture(); await using var runtime = f.Runtime();
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SetSystemProxyAsync(true, false, default));
        await runtime.SaveAsync(Config(), default); await runtime.StartAsync(false, default);
        await runtime.SetSystemProxyAsync(true, false, default); Assert.True(runtime.Snapshot().SystemProxyEnabled);
        await runtime.SetSystemProxyAsync(false, false, default); Assert.False(runtime.Snapshot().SystemProxyEnabled);
        Assert.True(runtime.Snapshot().Running);
    }
    [Fact] public async Task StoppedSnapshotReportsMissingIpsWhenConfiguredIpsAreNotAttached() {
        using var f = new Fixture(); await using var runtime = f.Runtime();
        await runtime.SaveAsync(Config() with { LocalIps = ["192.0.2.1", "192.0.2.2"] }, default);
        var snap = runtime.Snapshot();
        Assert.Equal("ips_missing", snap.State);
        Assert.Equal(["192.0.2.2"], snap.MissingIps);
    }
    [Fact] public void LegacyBrokenHealthCheckDefaultIsUpgradedToDefaultHttpsEndpoint() {
        using var f = new Fixture();
        f.Files.Write("config.json", Config() with { HealthCheckUrl = AggregationConfig.LegacyBrokenHealthCheckUrl });
        var runtime = f.Runtime();
        Assert.Equal(AggregationConfig.DefaultHealthCheckUrl, runtime.Config.HealthCheckUrl);
    }
    [Fact] public async Task StaleProxyRecoveryIsRestoredOnStartupAndOnStartRetry() {
        using var f = new Fixture();
        var stale = new ProxyRecovery("stale", new ProxyValues(0, "10.0.0.1:8080", null, null),
            new ProxyValues(1, "127.0.0.1:17891", "<local>", null), Committed: true);
        f.Files.Write("proxy-recovery.json", stale);
        f.Proxy.Values = stale.Applied;
        await using (var runtime = f.Runtime()) {
            Assert.Equal(stale.Before, f.Proxy.Values);
            Assert.Null(f.Files.Read<ProxyRecovery>("proxy-recovery.json"));
        }

        f.Files.Write("proxy-recovery.json", stale);
        f.Proxy.Values = stale.Applied;
        f.Proxy.Fail = true;
        await using (var runtime = f.Runtime()) {
            Assert.NotNull(f.Files.Read<ProxyRecovery>("proxy-recovery.json"));
            f.Proxy.Fail = false;
            await runtime.SaveAsync(Config() with { SystemProxyEnabled = true }, default);
            await runtime.StartAsync(true, default);
            Assert.True(runtime.Snapshot().Running);
            Assert.True(runtime.Snapshot().SystemProxyEnabled);
        }
    }
    [Fact] public async Task ConfigBundlePrunesAbsentManagedAddressesFromJournal() {
        using var f = new Fixture();
        f.Files.Write("managed-addresses.json", new[] {
            new ManagedAddress("synthetic", 7, "192.0.2.1", 24, "added"),
            new ManagedAddress("synthetic", 7, "192.0.2.99", 24, "added")
        });
        await using var runtime = f.Runtime();
        var bundle = runtime.ConfigBundle();
        var managedIps = (string[])bundle.GetType().GetProperty("managed_ips")!.GetValue(bundle)!;
        Assert.Equal(["192.0.2.1"], managedIps);
        Assert.Equal(["192.0.2.1"], (f.Files.Read<ManagedAddress[]>("managed-addresses.json") ?? []).Select(e => e.Ip).ToArray());
    }
    private static AggregationConfig Config() => new() { LocalIps = ["192.0.2.1"], InterfaceName = "synthetic", HealthCheckEnabled = false,
        HttpListen = "127.0.0.1:" + FreePort(), Socks5Listen = "127.0.0.1:" + FreePort() };
    private static int FreePort() { using var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); return ((IPEndPoint)l.LocalEndpoint).Port; }
    private sealed class Fixture : IDisposable {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "xke-bw-runtime-" + Guid.NewGuid().ToString("N"));
        public StateFiles Files { get; }
        public FakeProxy Proxy { get; } = new();
        public Fixture() => Files = new(_root);
        public AggregationRuntime Runtime() => new(Files, Proxy, () => [new("synthetic", "synthetic", "synthetic", 7, true, false, ["192.0.2.1"], "255.255.255.0", "")]);
        public void Dispose() => Directory.Delete(_root, true);
    }
    private sealed class FakeProxy : ISystemProxy {
        public int Writes; public bool Fail; public ProxyValues Values = new(null, null, null, null);
        public ProxyValues Read() => Values;
        public void Write(ProxyValues values) { Writes++; if (Fail) throw new IOException("synthetic failure"); Values = values; }
    }
}
