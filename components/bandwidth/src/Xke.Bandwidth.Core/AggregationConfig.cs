using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Xke.Bandwidth;

public static class Wire
{
    public const int Version = 1;
    public static readonly JsonSerializerOptions Json = new() {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true, MaxDepth = 32 };
}

public sealed record AddressPool(string Prefix = "", int Start = 0, int Count = 0);

public sealed record AggregationConfig
{
    public string InterfaceName { get; init; } = "";
    public string BindInterface { get; init; } = "auto";
    public string[] LocalIps { get; init; } = [];
    public AddressPool Pool { get; init; } = new();
    public string Strategy { get; init; } = "round-robin";
    public Dictionary<string, double> Weights { get; init; } = [];
    public int MaxConnsPerIp { get; init; }
    public string Socks5Listen { get; init; } = "127.0.0.1:17890";
    public string HttpListen { get; init; } = "127.0.0.1:17891";
    public bool SystemProxyEnabled { get; init; }
    public bool RestoreProxyOnExit { get; init; } = true;
    public string DnsMode { get; init; } = "doh";
    public string[] DnsServers { get; init; } = ["223.5.5.5", "119.29.29.29"];
    public string DohUrl { get; init; } = "https://dns.alidns.com/resolve";
    public bool HealthCheckEnabled { get; init; } = true;
    public int HealthCheckIntervalSeconds { get; init; } = 30;
    public int HealthCheckTimeoutSeconds { get; init; } = 3;
    public const string LegacyBrokenHealthCheckUrl = "https://www.msftconnecttest.com/connecttest.txt";
    public const string DefaultHealthCheckUrl = "https://connect.rom.miui.com/generate_204";
    public string HealthCheckUrl { get; init; } = DefaultHealthCheckUrl;
    public string FallbackIp { get; init; } = "";
    public string[] Bypass { get; init; } = [];

    private static readonly HashSet<string> SupportedStrategies = new(StringComparer.Ordinal)
    {
        "round-robin",
        "least-conn",
        "weighted",
        "random",
    };

    public IPAddress[] Validate()
    {
        if (LocalIps is null || Pool is null || Weights is null || DnsServers is null || Bypass is null
            || InterfaceName is null || BindInterface is null || Strategy is null || Socks5Listen is null || HttpListen is null
            || DnsMode is null || DohUrl is null || HealthCheckUrl is null || FallbackIp is null || Pool.Prefix is null
            || LocalIps.Any(s => s is null) || DnsServers.Any(s => s is null) || Bypass.Any(s => s is null))
            throw new ArgumentException("配置集合不能为空");
        var source = LocalIps.Length > 0 ? LocalIps : ExpandPool();
        if (source.Length > 64) throw new ArgumentException("最多64个源地址");
        var ips = source.Select(ParseSource).Distinct().ToArray();
        if (ips.Length != source.Length) throw new ArgumentException("源地址不能重复");
        var socks = ListenEndpoint(Socks5Listen); var http = ListenEndpoint(HttpListen);
        if (socks.Equals(http)) throw new ArgumentException("代理端口不能相同");
        if (!SupportedStrategies.Contains(Strategy)) throw new NotSupportedException("不支持的分流策略：" + Strategy);
        if (Weights.Count > 64) throw new ArgumentException("权重条目过多");
        foreach (var (key, weight) in Weights)
        {
            _ = ParseSource(key);
            if (!double.IsFinite(weight) || weight <= 0 || weight > 1000)
                throw new ArgumentException("源 IP 权重须在 (0, 1000] 范围内");
        }
        if (InterfaceName.Length > 256 || LocalIps.Any(s => s.Length > 15) || Bypass.Any(s => s.Length > 253)
            || DohUrl.Length > 2048 || HealthCheckUrl.Length > 2048) throw new ArgumentException("配置字段过长");
        if (MaxConnsPerIp is < 0 or > 65536) throw new ArgumentException("并发限制无效");
        if (BindInterface != "auto") throw new ArgumentException("组件要求绑定所选网卡，bind_interface必须为auto");
        if (!string.IsNullOrEmpty(FallbackIp)) _ = ParseSource(FallbackIp);
        if (DnsMode is not ("doh" or "system")) throw new NotSupportedException("当前支持doh或system解析");
        _ = HttpsUri(DohUrl);
        if (DnsServers.Length > 8) throw new ArgumentException("DNS服务器过多");
        foreach (var server in DnsServers) _ = ParseSource(server);
        if (HealthCheckIntervalSeconds is < 5 or > 3600 || HealthCheckTimeoutSeconds is < 1 or > 30)
            throw new ArgumentException("健康检查时间无效");
        var health = HttpsUri(HealthCheckUrl);
        if (health.Scheme != "https" || health.UserInfo.Length > 0) throw new ArgumentException("健康检查必须使用无凭据HTTPS地址");
        if (!RestoreProxyOnExit) throw new ArgumentException("不允许退出后遗留本组件系统代理");
        if (Bypass.Length > 128) throw new ArgumentException("绕过规则过多");
        _ = new BypassRules(Bypass);
        return ips;
    }

    private string[] ExpandPool()
    {
        if (Pool.Prefix.Length == 0 && Pool.Count == 0 && Pool.Start == 0) return [];
        if (Pool.Count is < 1 or > 64 || Pool.Start < 1 || Pool.Start + Pool.Count - 1 > 254)
            throw new ArgumentException("地址池范围无效");
        return Enumerable.Range(Pool.Start, Pool.Count).Select(n => Pool.Prefix + n.ToString(CultureInfo.InvariantCulture)).ToArray();
    }
    public static IPAddress ParseSource(string value)
    {
        var parts = (value ?? "").Split('.');
        if (parts.Length != 4 || parts.Any(p => p.Length == 0 || p.Length > 3 || p.Length > 1 && p[0] == '0'
            || !p.All(char.IsAsciiDigit) || !byte.TryParse(p, out _))) throw new ArgumentException("需要标准IPv4地址");
        var ip = IPAddress.Parse(value!); var b = ip.GetAddressBytes();
        if (b[0] == 0 || b[0] >= 224 || IPAddress.IsLoopback(ip) || IsFake(ip) || ip.Equals(IPAddress.Broadcast)) throw new ArgumentException("不能用保留地址作为源地址");
        return ip;
    }
    public static bool IsFake(IPAddress ip) { var b = ip.GetAddressBytes(); return b.Length == 4 && b[0] == 198 && b[1] is 18 or 19; }
    public static IPEndPoint ListenEndpoint(string address)
    {
        if (!IPEndPoint.TryParse(address, out var ep) || ep.Address.AddressFamily != AddressFamily.InterNetwork
            || !IPAddress.IsLoopback(ep.Address) || ep.Port == 0) throw new ArgumentException("监听必须为IPv4回环地址及非零端口");
        return ep;
    }
    public static Uri HttpsUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length > 0
            || uri.Fragment.Length > 0) throw new ArgumentException("需要无凭据HTTPS URL");
        return uri;
    }
}

public sealed class BypassRules
{
    private readonly List<(uint Network, uint Mask)> _networks = [];
    private readonly HashSet<string> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _suffixes = [];
    public BypassRules(IEnumerable<string> rules)
    {
        foreach (var raw in rules) {
            var rule = raw.Trim();
            if (rule.Contains('/')) {
                var pair = rule.Split('/');
                if (pair.Length != 2 || !IPAddress.TryParse(pair[0], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork
                    || !int.TryParse(pair[1], out var bits) || bits is < 0 or > 32) throw new ArgumentException("CIDR绕过规则无效");
                uint mask = bits == 0 ? 0 : uint.MaxValue << (32 - bits);
                _networks.Add((Number(ip) & mask, mask));
            } else if (rule.StartsWith("*.", StringComparison.Ordinal) && Uri.CheckHostName(rule[2..]) == UriHostNameType.Dns)
                _suffixes.Add(rule[1..]);
            else if (Uri.CheckHostName(rule) != UriHostNameType.Unknown) _hosts.Add(rule);
            else throw new ArgumentException("绕过规则无效");
        }
    }
    public bool MatchHost(string host) => _hosts.Contains(host) || _suffixes.Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    public bool MatchIp(IPAddress ip) => IPAddress.IsLoopback(ip) || ip.AddressFamily == AddressFamily.InterNetwork
        && _networks.Any(n => (Number(ip) & n.Mask) == n.Network);
    private static uint Number(IPAddress ip) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
}
