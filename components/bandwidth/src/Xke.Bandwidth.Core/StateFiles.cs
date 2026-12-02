using System.Text.Json;

namespace Xke.Bandwidth;

public sealed class StateFiles
{
    public string Root { get; }
    public StateFiles(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
        for (var p = new DirectoryInfo(Root); p is not null; p = p.Parent)
            if ((p.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("组件状态目录不能经过链接");
    }
    private string Resolve(string name)
    {
        if (Path.GetFileName(name) != name) throw new ArgumentException("非法状态文件名");
        var path = Path.Combine(Root, name);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("状态文件不能是链接");
        return path;
    }
    public T? Read<T>(string name)
    {
        var path = Resolve(name);
        if (!File.Exists(path)) return default;
        if (new FileInfo(path).Length > 262144) throw new IOException("状态文件过大");
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Wire.Json) ?? throw new InvalidDataException("状态文件无效");
    }
    public void Write<T>(string name, T value)
    {
        var path = Resolve(name); var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) {
                JsonSerializer.Serialize(stream, value, Wire.Json); stream.Flush(true);
            }
            File.Move(temp, path, true);
        } finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public void Delete(string name) => File.Delete(Resolve(name));
    public IDisposable AcquireLease() => new FileStream(Resolve("instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    public IDisposable AcquireAddressLease() => new FileStream(Resolve("address.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
}

public sealed record ProxyValues(int? Enable, string? Server, string? Override, string? AutoConfigUrl);
public sealed record ProxyRecovery(string Owner, ProxyValues Before, ProxyValues Applied, bool Committed = false);
public interface ISystemProxy
{
    ProxyValues Read();
    void Write(ProxyValues values);
    IDisposable? AcquireOwnership() => null;
}

/// <summary>Only restores values still owned by this lease; never fights another proxy application.</summary>
public sealed class SystemProxyLease(StateFiles files, ISystemProxy platform)
{
    private IDisposable? _ownership;
    public bool HasPendingRecovery => files.Read<ProxyRecovery>("proxy-recovery.json") is not null;
    public bool Owned => files.Read<ProxyRecovery>("proxy-recovery.json") is { } record && platform.Read() == record.Applied;
    public void Enable(string httpAddress, bool replaceExisting)
    {
        if (files.Read<ProxyRecovery>("proxy-recovery.json") is not null)
            throw new InvalidOperationException("存在代理恢复记录，请先执行recover或停止本次租约");
        _ownership ??= platform.AcquireOwnership();
        ProxyValues before;
        try { before = platform.Read(); }
        catch { ReleaseOwnership(); throw; }
        if (!replaceExisting && (before.Enable == 1 || !string.IsNullOrEmpty(before.AutoConfigUrl))) {
            ReleaseOwnership();
            throw new InvalidOperationException("检测到其他系统代理/PAC；请保留指定应用模式或显式确认临时替换");
        }
        var applied = new ProxyValues(1, "http=" + httpAddress + ";https=" + httpAddress, "<local>;127.*;[::1]", null);
        var record = new ProxyRecovery(Guid.NewGuid().ToString("N"), before, applied);
        try { files.Write("proxy-recovery.json", record); }
        catch { ReleaseOwnership(); throw; }
        try {
            platform.Write(applied);
            if (platform.Read() != applied) throw new IOException("系统代理回读不一致");
            files.Write("proxy-recovery.json", record with { Committed = true });
        } catch {
            // Writing multiple registry values can fail partway. Restore only fields matching
            // our intended values; do not overwrite concurrent changes made by another tool.
            Restore(); throw;
        }
    }
    public bool Restore()
    {
        var record = files.Read<ProxyRecovery>("proxy-recovery.json");
        if (record is null) { ReleaseOwnership(); return true; }
        _ownership ??= platform.AcquireOwnership();
        var current = platform.Read();
        // The endpoint is the ownership authority. Changing only PAC/bypass must not leave
        // our listening port in Windows when the engine stops. Restore still-owned fields,
        // preserving fields the user changed; abandon the lease only for a different endpoint.
        if (current.Server != record.Applied.Server && current.Server != record.Before.Server) {
            files.Delete("proxy-recovery.json"); ReleaseOwnership(); return true;
        }
        var restored = new ProxyValues(
            current.Enable == record.Applied.Enable ? record.Before.Enable : current.Enable,
            current.Server == record.Applied.Server ? record.Before.Server : current.Server,
            current.Override == record.Applied.Override ? record.Before.Override : current.Override,
            current.AutoConfigUrl == record.Applied.AutoConfigUrl ? record.Before.AutoConfigUrl : current.AutoConfigUrl);
        if (current == restored) {
            files.Delete("proxy-recovery.json"); ReleaseOwnership(); return true;
        }
        files.Write("proxy-recovery.json", record with { Committed = false });
        platform.Write(restored);
        if (platform.Read() != restored) return false;
        files.Delete("proxy-recovery.json"); ReleaseOwnership(); return true;
    }
    private void ReleaseOwnership() { _ownership?.Dispose(); _ownership = null; }
}
