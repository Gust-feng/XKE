using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Xke.Bandwidth;

[SupportedOSPlatform("windows")]
public sealed class WindowsSystemProxy : ISystemProxy
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    public IDisposable AcquireOwnership()
    {
        var root = new StateFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XKE", "BandwidthControl"));
        try { return root.AcquireLease(); }
        catch (IOException ex) { throw new IOException("另一个组件实例持有系统代理控制权", ex); }
    }
    public ProxyValues Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key) ?? throw new IOException("无法读取当前用户代理设置");
        return new(key.GetValue("ProxyEnable") is int n ? n : null, key.GetValue("ProxyServer") as string,
            key.GetValue("ProxyOverride") as string, key.GetValue("AutoConfigURL") as string);
    }
    public void Write(ProxyValues values)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key, true);
        Set(key, "ProxyServer", values.Server); Set(key, "ProxyOverride", values.Override);
        Set(key, "AutoConfigURL", values.AutoConfigUrl); Set(key, "ProxyEnable", values.Enable);
        key.Flush();
        if (!InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0) || !InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0))
            throw new IOException("系统代理设置已写入，但通知Windows失败；请重试恢复");
    }
    private static void Set(RegistryKey key, string name, object? value)
    {
        if (value is null) key.DeleteValue(name, false);
        else key.SetValue(name, value, value is int ? RegistryValueKind.DWord : RegistryValueKind.String);
    }
    [DllImport("wininet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOption(IntPtr handle, uint option, IntPtr buffer, uint length);
}
