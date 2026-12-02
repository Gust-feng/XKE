using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Xke.Bandwidth;

public sealed record Adapter(string Id, string Name, string Description, int Index, bool Up, bool IsVirtual,
    string[] Ipv4, string SubnetMask, string Gateway);

public static class Adapters
{
    public static Adapter[] Inspect() => NetworkInterface.GetAllNetworkInterfaces().Select(n => {
        var p = n.GetIPProperties();
        var addresses = p.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).ToArray();
        var virtualName = new[] { "tun", "tap", "vmware", "virtual", "hyper-v", "clash", "mihomo", "wintun", "loopback" }
            .Any(s => (n.Name + " " + n.Description).Contains(s, StringComparison.OrdinalIgnoreCase));
        int index;
        try { index = n.Supports(NetworkInterfaceComponent.IPv4) ? p.GetIPv4Properties()?.Index ?? 0 : 0; }
        catch (NetworkInformationException) { index = 0; }
        return new Adapter(n.Id, n.Name, n.Description, index,
            n.OperationalStatus == OperationalStatus.Up, virtualName || n.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel,
            addresses.Select(a => a.Address.ToString()).ToArray(), addresses.FirstOrDefault()?.IPv4Mask.ToString() ?? "",
            p.GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "");
    }).ToArray();

    public static Adapter Select(AggregationConfig config, IEnumerable<Adapter> adapters)
    {
        var ips = config.Validate().Select(i => i.ToString()).ToArray();
        var choices = adapters.Where(a => a.Up && a.Index > 0 && !a.IsVirtual && (config.InterfaceName.Length == 0
            ? !a.IsVirtual && ips.Length > 0 && ips.All(a.Ipv4.Contains)
            : a.Id == config.InterfaceName || a.Name == config.InterfaceName)).ToArray();
        if (choices.Length != 1) throw new InvalidOperationException("请先选择已连接的物理网卡");
        var selected = choices[0];
        if (ips.Any(ip => !selected.Ipv4.Contains(ip))) throw new InvalidOperationException("所选网卡尚未添加这些源 IP");
        if (config.FallbackIp.Length > 0 && !selected.Ipv4.Contains(config.FallbackIp))
            throw new InvalidOperationException("兜底 IP 必须属于当前网卡");
        return selected;
    }
}
