using System.Net;
using System.Text.Json;
using Xke.Bandwidth;
using Xunit;

namespace Xke.Bandwidth.Tests;

public sealed class ConfigurationTests
{
    [Fact] public void DefaultsHaveNoSchoolAddressAndDoNotTakeSystemProxy() {
        var c = new AggregationConfig(); Assert.Empty(c.Validate()); Assert.Empty(c.InterfaceName);
        Assert.Empty(c.FallbackIp); Assert.Empty(c.Bypass); Assert.False(c.SystemProxyEnabled);
        Assert.Equal(0, c.Pool.Count);
    }
    [Theory]
    [InlineData("0.0.0.0:17890")][InlineData("192.0.2.1:17890")][InlineData("127.0.0.1:0")]
    public void PublicOrZeroPortListenerRejected(string endpoint) => Assert.Throws<ArgumentException>(() => (new AggregationConfig { HttpListen = endpoint }).Validate());
    [Theory]
    [InlineData("192.0.2.001")][InlineData("198.18.0.1")][InlineData("224.0.0.1")][InlineData("0.0.0.0")]
    public void InvalidSourceRejected(string ip) => Assert.Throws<ArgumentException>(() => (new AggregationConfig { LocalIps = [ip] }).Validate());
    [Fact] public void PoolHasBoundsAndExplicitIpsWin() {
        var c = new AggregationConfig { Pool = new("192.0.2.", 250, 6) };
        Assert.Throws<ArgumentException>(() => c.Validate());
        Assert.Equal("192.0.2.1", (c with { LocalIps = ["192.0.2.1"] }).Validate().Single().ToString());
    }
    [Fact] public void UnsupportedOptionsAreNotSilentlyAccepted() {
        Assert.Throws<NotSupportedException>(() => (new AggregationConfig { DnsMode = "udp" }).Validate());
        Assert.Throws<NotSupportedException>(() => (new AggregationConfig { Strategy = "unknown" }).Validate());
        Assert.Throws<ArgumentException>(() => (new AggregationConfig { Weights = new() { ["192.0.2.1"] = 0 } }).Validate());
        Assert.Throws<ArgumentException>(() => (new AggregationConfig { RestoreProxyOnExit = false }).Validate());
        Assert.Throws<ArgumentException>(() => (new AggregationConfig { DohUrl = "http://example.test/" }).Validate());
    }
    [Theory]
    [InlineData("round-robin")][InlineData("least-conn")][InlineData("weighted")][InlineData("random")]
    public void SupportedStrategiesValidateCleanly(string strategy) {
        var c = new AggregationConfig { LocalIps = ["192.0.2.1"], Strategy = strategy, Weights = strategy == "weighted" ? new() { ["192.0.2.1"] = 2 } : [] };
        Assert.Single(c.Validate());
    }
    [Fact] public void UnknownJsonFieldsRejected() => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AggregationConfig>("{\"gateway_override\":\"192.0.2.1\"}", Wire.Json));
    [Fact] public void NoSchoolNetworkInferredFromPrivateAddress() {
        var rules = new BypassRules([]);
        Assert.False(rules.MatchIp(IPAddress.Parse("10.1.2.3")));
        Assert.False(rules.MatchIp(IPAddress.Parse("192.168.1.1")));
        Assert.True(rules.MatchIp(IPAddress.Loopback));
    }
    [Fact] public void ExplicitBypassRulesMatch() {
        var rules = new BypassRules(["192.0.2.0/24", "*.example.test"]);
        Assert.True(rules.MatchHost("service.example.test")); Assert.False(rules.MatchHost("service.example.test.evil"));
        Assert.True(rules.MatchIp(IPAddress.Parse("192.0.2.5"))); Assert.False(rules.MatchIp(IPAddress.Parse("192.0.3.5")));
    }
    [Fact] public void SourceMustBelongToSelectedAdapterAndAutoCannotGuess() {
        var c = new AggregationConfig { LocalIps = ["192.0.2.1"] };
        var a = new Adapter("one", "physical", "test", 2, true, false, ["192.0.2.1"], "255.255.255.0", "");
        Assert.Equal(a, Adapters.Select(c, [a]));
        Assert.Throws<InvalidOperationException>(() => Adapters.Select(c, [a, a with { Id = "two" }]));
        Assert.Throws<InvalidOperationException>(() => Adapters.Select(c with { FallbackIp = "192.0.2.2" }, [a]));
    }
}

public sealed class RecoveryTests
{
    [Fact] public void ProxyIsBackedUpRestoredIncludingAbsentValues() {
        using var f = new Fixture(); var original = f.Platform.Values;
        f.Lease.Enable("127.0.0.1:17891", false); Assert.True(f.Lease.Owned);
        Assert.True(f.Lease.Restore()); Assert.Equal(original, f.Platform.Values); Assert.False(f.Lease.Owned);
    }
    [Fact] public void ExistingProxyAndPacRequireExplicitConfirmation() {
        using var f = new Fixture(); f.Platform.Values = new(1, "other:1234", "", "https://example.test/proxy.pac");
        Assert.Throws<InvalidOperationException>(() => f.Lease.Enable("127.0.0.1:17891", false));
        var before = f.Platform.Values; f.Lease.Enable("127.0.0.1:17891", true); f.Lease.Restore(); Assert.Equal(before, f.Platform.Values);
    }
    [Fact] public void ExternalProxyChangeIsNotOverwritten() {
        using var f = new Fixture(); f.Lease.Enable("127.0.0.1:17891", false);
        var other = new ProxyValues(1, "new-proxy:9999", "different", "https://example.test/new.pac");
        f.Platform.Values = other; Assert.True(f.Lease.Restore()); Assert.Equal(other, f.Platform.Values);
    }
    [Fact] public void ExternalPacOrOverrideChangeIsNotOverwritten() {
        using var f = new Fixture(); f.Lease.Enable("127.0.0.1:17891", false);
        var other = f.Platform.Values with { AutoConfigUrl = "https://example.test/changed.pac", Override = "changed" };
        f.Platform.Values = other; Assert.True(f.Lease.Restore());
        Assert.Equal(new ProxyValues(null, null, "changed", other.AutoConfigUrl), f.Platform.Values);
    }
    [Fact] public void FailedRestoreKeepsJournalForRetry() {
        using var f = new Fixture(); f.Lease.Enable("127.0.0.1:17891", false); f.Platform.Fail = true;
        Assert.Throws<IOException>(() => f.Lease.Restore()); Assert.NotNull(f.Files.Read<ProxyRecovery>("proxy-recovery.json"));
        f.Platform.Fail = false; Assert.True(f.Lease.Restore());
    }
    [Fact] public void StateLeasePreventsTwoOwners() {
        using var f = new Fixture(); using var owner = f.Files.AcquireLease(); Assert.Throws<IOException>(() => f.Files.AcquireLease());
    }
    private sealed class Fixture : IDisposable {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "xke-bw-test-" + Guid.NewGuid().ToString("N"));
        public StateFiles Files { get; }
        public FakeProxy Platform { get; } = new();
        public SystemProxyLease Lease { get; }
        public Fixture() { Files = new(_root); Lease = new(Files, Platform); }
        public void Dispose() => Directory.Delete(_root, true);
    }
    private sealed class FakeProxy : ISystemProxy {
        public ProxyValues Values = new(null, null, null, null); public bool Fail;
        public ProxyValues Read() => Values;
        public void Write(ProxyValues values) { if (Fail) throw new IOException("synthetic failure"); Values = values; }
    }
}
