using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Xke.Bandwidth;

public sealed record AddressEntry(string Ip, int PrefixLength, bool SkipAsSource);
public sealed record AddressSnapshot(string InterfaceId, string InterfaceName, int Index, bool Dhcp, AddressEntry[] Addresses, bool Up = true);
public sealed record ManagedAddress(string InterfaceId, int InterfaceIndex, string Ip, int PrefixLength, string Phase);
public interface IAddressPlatform
{
    bool CanModify { get; }
    AddressSnapshot Inspect(string interfaceName);
    void Add(int index, string ip, int prefixLength);
    void Remove(int index, string ip, int prefixLength);
}
public sealed record AddressAction(bool Ok, bool NeedAdmin, string InterfaceName, string[] Added, string[] Existed,
    string[] Removed, string[] Missing, string Message);

/// <summary>Explicit address preparation, separate from normal proxy start/stop. Never elevates itself.</summary>
public sealed class AddressManager(StateFiles files, IAddressPlatform platform)
{
    private const string File = "managed-addresses.json";
    public ManagedAddress[] Managed => files.Read<ManagedAddress[]>(File) ?? [];
    public AddressAction Apply(string name, string[] addresses)
    {
        var ips = addresses.Select(AggregationConfig.ParseSource).Distinct().ToArray();
        if (ips.Length is < 1 or > 64) throw new ArgumentException("需要1至64个明确地址");
        var before = platform.Inspect(name);
        if (!before.Up) throw new InvalidOperationException("所选网卡未连接，请先连接网卡后再配置源 IP");
        var requested = ips.Select(i => i.ToString()).ToHashSet(StringComparer.Ordinal);
        var pendingOverlap = Managed.Any(a => a.InterfaceId == before.InterfaceId && a.Phase == "pending" && requested.Contains(a.Ip));
        if (pendingOverlap) throw new InvalidOperationException("存在未完成的源 IP 操作记录，请先清理后重试");
        var superseded = Managed.Where(a => a.InterfaceId == before.InterfaceId && a.Phase is "added" or "pending" && !requested.Contains(a.Ip)).ToArray();
        var missing = ips.Where(ip => !before.Addresses.Any(a => a.Ip == ip.ToString())).ToArray();
        var existed = ips.Except(missing).Select(i => i.ToString()).ToArray();
        if (missing.Length == 0 && superseded.Length == 0) return new(true, false, before.InterfaceName, [], existed, [], [], "源 IP 已就绪");
        var plans = missing.Select(ip => {
            var prefixes = before.Addresses.Where(a => SameSubnet(ip, IPAddress.Parse(a.Ip), a.PrefixLength)).Select(a => a.PrefixLength).Distinct().ToArray();
            if (prefixes.Length != 1) throw new InvalidOperationException("所选源 IP 与当前网卡不在同一网段");
            var prefix = prefixes[0];
            if (prefix < 31 && IsBoundary(ip, prefix)) throw new ArgumentException("不能添加网络地址或广播地址");
            if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.GetAddressBytes()[0] == 169 && ip.GetAddressBytes()[1] == 254)
                throw new ArgumentException("不能自动添加回环或链路本地地址");
            if (Managed.Any(a => a.InterfaceId == before.InterfaceId && a.Ip == ip.ToString()))
                throw new InvalidOperationException("存在未完成的源 IP 操作记录，请先清理后重试");
            return new ManagedAddress(before.InterfaceId, before.Index, ip.ToString(), prefix, "pending");
        }).ToArray();
        if (!platform.CanModify) return new(false, true, before.InterfaceName, [], existed, [], missing.Select(i => i.ToString()).ToArray(), "需要管理员权限以配置源地址");
        var removed = new List<string>();
        foreach (var stale in superseded) {
            var fresh = platform.Inspect(before.InterfaceId);
            var actual = fresh.Addresses.SingleOrDefault(a => a.Ip == stale.Ip);
            if (actual is null) { files.Write(File, Managed.Where(a => a != stale).ToArray()); continue; }
            if (!actual.SkipAsSource || actual.PrefixLength != stale.PrefixLength || fresh.Addresses.Length <= 1) continue;
            try {
                platform.Remove(fresh.Index, stale.Ip, stale.PrefixLength);
                if (!platform.Inspect(before.InterfaceId).Addresses.Any(a => a.Ip == stale.Ip)) {
                    files.Write(File, Managed.Where(a => a != stale).ToArray());
                    removed.Add(stale.Ip);
                }
            } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        }
        var added = new List<string>();
        foreach (var plan in plans) {
            var journal = Managed.Append(plan).ToArray(); files.Write(File, journal);
            try {
                platform.Add(plan.InterfaceIndex, plan.Ip, plan.PrefixLength);
                var after = platform.Inspect(before.InterfaceId);
                if (!after.Addresses.Any(a => a.Ip == plan.Ip && a.SkipAsSource && a.PrefixLength == plan.PrefixLength))
                    throw new IOException("附加源 IP 校验失败，已保留记录供清理");
                if (after.Dhcp != before.Dhcp || before.Addresses.Any(a => !after.Addresses.Contains(a) && !removed.Contains(a.Ip)))
                    throw new IOException("网卡原有配置发生变化，已停止后续操作");
                files.Write(File, Managed.Select(a => a == plan ? a with { Phase = "added" } : a).ToArray());
                added.Add(plan.Ip);
            } catch {
                // Only roll back entries actually verified as our skip-as-source additions.
                // Keep ambiguous/pending entries rather than claiming a clean rollback.
                return new(false, false, before.InterfaceName, added.ToArray(), existed, removed.ToArray(), plans.Select(p => p.Ip).Except(added).ToArray(),
                    "源 IP 添加未全部完成，请清理后重试");
            }
        }
        return new(true, false, before.InterfaceName, added.ToArray(), existed, removed.ToArray(), [], "源 IP 已添加到网卡");
    }
    public AddressAction Clean(string name)
    {
        var current = platform.Inspect(name); var owned = Managed.Where(a => a.InterfaceId == current.InterfaceId).ToArray();
        var absent = owned.Where(a => !current.Addresses.Any(b => b.Ip == a.Ip)).ToArray();
        if (absent.Length > 0) files.Write(File, Managed.Except(absent).ToArray());
        owned = owned.Except(absent).ToArray();
        // Also discover orphan SkipAsSource=true secondary IPs when managed-addresses.json was reset/cleared.
        var orphanSecondaries = current.Addresses.Length > 1
            ? current.Addresses
                .Where(a => a.SkipAsSource && !owned.Any(o => o.Ip == a.Ip))
                .Select(a => new ManagedAddress(current.InterfaceId, current.Index, a.Ip, a.PrefixLength, "orphan"))
                .ToArray()
            : [];
        var targets = owned.Concat(orphanSecondaries).ToArray();
        if (targets.Length == 0) return new(true, false, current.InterfaceName, [], [], [], [], "没有可清理的附加源 IP");
        if (!platform.CanModify) return new(false, true, current.InterfaceName, [], [], [], targets.Select(a => a.Ip).ToArray(), "需要管理员权限以清理源地址");
        var removed = new List<string>();
        foreach (var entry in targets) {
            var fresh = platform.Inspect(current.InterfaceId);
            var actual = fresh.Addresses.SingleOrDefault(a => a.Ip == entry.Ip);
            // Do not remove an address adopted/changed by another tool, or the interface's last address.
            if (entry.Phase is not ("added" or "pending" or "orphan") || actual is null || !actual.SkipAsSource || actual.PrefixLength != entry.PrefixLength || fresh.Addresses.Length <= 1) continue;
            try {
                platform.Remove(fresh.Index, entry.Ip, entry.PrefixLength);
                if (platform.Inspect(current.InterfaceId).Addresses.Any(a => a.Ip == entry.Ip)) continue;
                if (entry.Phase != "orphan") files.Write(File, Managed.Where(a => a != entry).ToArray());
                removed.Add(entry.Ip);
            } catch (Exception ex) when (ex is IOException or InvalidOperationException) { /* retain failed entry */ }
        }
        var remaining = Managed.Where(a => a.InterfaceId == current.InterfaceId).Select(a => a.Ip)
            .Concat(platform.Inspect(current.InterfaceId).Addresses.Where(a => a.SkipAsSource).Select(a => a.Ip))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return new(remaining.Length == 0, false, current.InterfaceName, [], [], removed.ToArray(), remaining,
            remaining.Length == 0 ? "已清理附加源 IP" : "部分源 IP 清理未完成，请重试");
    }
    private static bool SameSubnet(IPAddress a, IPAddress b, int prefix) {
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        return (Number(a) & mask) == (Number(b) & mask);
    }
    private static bool IsBoundary(IPAddress ip, int prefix) {
        uint hostMask = prefix == 0 ? uint.MaxValue : uint.MaxValue >> prefix;
        return (Number(ip) & hostMask) is 0 || (Number(ip) & hostMask) == hostMask;
    }
    private static uint Number(IPAddress ip) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
}

[SupportedOSPlatform("windows")]
public sealed class WindowsAddressPlatform : IAddressPlatform
{
    public bool CanModify {
        get { using var identity = WindowsIdentity.GetCurrent(); return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator); }
    }
    public AddressSnapshot Inspect(string name)
    {
        var n = NetworkInterface.GetAllNetworkInterfaces().SingleOrDefault(n => n.Id == name || n.Name == name)
            ?? throw new InvalidOperationException("找不到指定网卡");
        var p = n.GetIPProperties();
        var index = p.GetIPv4Properties()?.Index ?? throw new InvalidOperationException("网卡没有IPv4");
        var entries = p.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => {
            var row = Row(index, a.Address.ToString(), a.PrefixLength);
            var error = GetUnicastIpAddressEntry(ref row);
            if (error != 0) throw new IOException("无法回读地址属性，错误=" + error);
            return new AddressEntry(a.Address.ToString(), a.PrefixLength, row.SkipAsSource != 0);
        }).ToArray();
        return new(n.Id, n.Name, index, p.GetIPv4Properties()!.IsDhcpEnabled, entries, n.OperationalStatus == OperationalStatus.Up);
    }
    public void Add(int index, string ip, int prefixLength) {
        var row = Row(index, ip, prefixLength); row.SkipAsSource = 1;
        var error = CreateUnicastIpAddressEntry(ref row); if (error != 0) throw new IOException("创建附加地址失败，错误=" + error);
        // Respect Windows duplicate-address detection before reporting a usable address.
        var deadline = Environment.TickCount64 + 5000;
        do {
            row = Row(index, ip, prefixLength); error = GetUnicastIpAddressEntry(ref row);
            if (error != 0) throw new IOException("附加地址回读失败，错误=" + error);
            if (row.DadState == 4) return; // IpDadStatePreferred
            if (row.DadState is 0 or 2) {
                var remove = Row(index, ip, prefixLength); _ = DeleteUnicastIpAddressEntry(ref remove);
                throw new IOException("Windows检测到地址冲突或地址不可用，已尝试撤销本次新增地址");
            }
            Thread.Sleep(25);
        } while (Environment.TickCount64 < deadline);
        var removeTimeout = Row(index, ip, prefixLength);
        _ = DeleteUnicastIpAddressEntry(ref removeTimeout);
        throw new IOException("Windows地址验证超时，已尝试撤销本次新增地址");
    }
    public void Remove(int index, string ip, int prefixLength) {
        var row = Row(index, ip, prefixLength);
        var error = DeleteUnicastIpAddressEntry(ref row); if (error != 0) throw new IOException("清理附加地址失败，错误=" + error);
    }
    private static NativeRow Row(int index, string ip, int prefix) {
        var row = new NativeRow(); InitializeUnicastIpAddressEntry(ref row);
        row.Family = 2; var bytes = IPAddress.Parse(ip).GetAddressBytes();
        row.Address = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        row.InterfaceIndex = (uint)index; row.OnLinkPrefixLength = checked((byte)prefix); return row;
    }
    [StructLayout(LayoutKind.Explicit, Size = 80)]
    private struct NativeRow {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(4)] public uint Address;
        [FieldOffset(32)] public ulong InterfaceLuid;
        [FieldOffset(40)] public uint InterfaceIndex;
        [FieldOffset(60)] public byte OnLinkPrefixLength;
        [FieldOffset(61)] public byte SkipAsSource;
        [FieldOffset(64)] public uint DadState;
    }
    [DllImport("iphlpapi.dll")] private static extern void InitializeUnicastIpAddressEntry(ref NativeRow row);
    [DllImport("iphlpapi.dll")] private static extern uint GetUnicastIpAddressEntry(ref NativeRow row);
    [DllImport("iphlpapi.dll")] private static extern uint CreateUnicastIpAddressEntry(ref NativeRow row);
    [DllImport("iphlpapi.dll")] private static extern uint DeleteUnicastIpAddressEntry(ref NativeRow row);
}
