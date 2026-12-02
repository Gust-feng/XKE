using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Xke.Bandwidth;

public interface IAddressResolver
{
    Task<IPAddress[]> ResolveAsync(string host, bool local, CancellationToken token);
}

public sealed class AddressResolver(AggregationConfig config) : IAddressResolver, IDisposable
{
    // No system HTTP proxy; normal TLS verification remains enabled. No redirect to another resolver.
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
    private readonly ConcurrentDictionary<string, (DateTimeOffset Until, IPAddress[] Ips)> _cache = new(StringComparer.OrdinalIgnoreCase);
    public async Task<IPAddress[]> ResolveAsync(string host, bool local, CancellationToken token)
    {
        if (IPAddress.TryParse(host, out var literal)) return Validate([literal]);
        if (Uri.CheckHostName(host) != UriHostNameType.Dns) throw new ArgumentException("目标主机名无效");
        // Single-label and explicitly local suffixes must not be sent to public DNS.
        local |= !host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase);
        var key = (local ? "local:" : "public:") + host;
        if (_cache.TryGetValue(key, out var entry) && entry.Until > DateTimeOffset.UtcNow) return entry.Ips;
        IPAddress[] ips;
        if (local || config.DnsMode == "system") ips = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, token).ConfigureAwait(false);
        else {
            var uri = AggregationConfig.HttpsUri(config.DohUrl);
            var query = (uri.Query.Length == 0 ? "?" : "&") + "name=" + Uri.EscapeDataString(host) + "&type=A";
            using var response = await _http.GetAsync(uri + query, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var memory = new MemoryStream();
            var buffer = new byte[4096]; int count;
            while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0) {
                if (memory.Length + count > 32768) throw new InvalidDataException("DNS响应过大");
                memory.Write(buffer, 0, count);
            }
            using var json = JsonDocument.Parse(memory.ToArray());
            if (!json.RootElement.TryGetProperty("Status", out var status) || status.GetInt32() != 0
                || !json.RootElement.TryGetProperty("Answer", out var answers)) throw new IOException("DNS未返回有效答案");
            ips = answers.EnumerateArray().Where(a => a.GetProperty("type").GetInt32() == 1)
                .Select(a => IPAddress.Parse(a.GetProperty("data").GetString()!)).ToArray();
        }
        ips = Validate(ips);
        if (_cache.Count > 1024) _cache.Clear();
        _cache[key] = (DateTimeOffset.UtcNow.AddSeconds(30), ips);
        return ips;
    }
    private static IPAddress[] Validate(IPAddress[] ips)
    {
        var real = ips.Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !AggregationConfig.IsFake(ip)
            && !ip.Equals(IPAddress.Any) && ip.GetAddressBytes()[0] < 224).Distinct().ToArray();
        if (real.Length == 0) throw new IOException("没有可用IPv4，可能返回了fake-IP；未回退到默认路由");
        return real;
    }
    public void Dispose() => _http.Dispose();
}
