using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using Xke.Core.Desktop;

namespace Xke.DesktopHost;

internal sealed class WindowsDesktopStartupRegistrar : IDesktopStartupRegistrar
{
    public const string StartupArgument = "--xke-startup";
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovalSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "XKE.DotNet8.DesktopHost";

    private readonly string _executablePath;
    private readonly bool _development;

    public WindowsDesktopStartupRegistrar(string? executablePath = null, bool development = false)
    {
        _executablePath = ResolveExecutablePath(executablePath);
        _development = development;
    }

    public StartupRegistration GetRegistrationState()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: false);
        using var approval = Registry.CurrentUser.OpenSubKey(ApprovalSubKey, writable: false);
        return Inspect(key?.GetValue(ValueName) as string, approval?.GetValue(ValueName));
    }

    internal StartupRegistration Inspect(string? command, object? approval)
    {
        var registered = string.Equals(command?.Trim(), BuildCommand(), StringComparison.OrdinalIgnoreCase);
        var other = _development && !registered && !string.IsNullOrWhiteSpace(command);
        // Explorer owns this format. Never write the approval record or assume an unfamiliar value is enabled.
        bool? allowed = approval switch
        {
            null => true,
            byte[] { Length: >= 4 } bytes => BitConverter.ToUInt32(bytes) switch
            {
                2 or 6 => true,
                3 or 7 => false,
                _ => null,
            },
            _ => null,
        };
        return new(registered, allowed, other);
    }

    public void SetRegistrationState(bool enabled)
    {
        if (GetRegistrationState().ManagedElsewhere)
            throw new InvalidOperationException("请在已注册的 XKE 版本中修改开机启动。");
        using var key = Registry.CurrentUser.CreateSubKey(RunSubKey, writable: true)
            ?? throw new InvalidOperationException("无法打开当前用户开机启动注册表项。");

        if (enabled)
        {
            key.SetValue(ValueName, BuildCommand(), RegistryValueKind.String);
            return;
        }

        key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    private string BuildCommand()
    {
        if (string.IsNullOrWhiteSpace(_executablePath))
        {
            throw new InvalidOperationException("无法解析桌面程序路径，不能注册开机自启。");
        }

        return $"\"{_executablePath}\" {StartupArgument}";
    }

    private static string ResolveExecutablePath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
        {
            return Path.GetFullPath(Environment.ProcessPath);
        }

        var processPath = Process.GetCurrentProcess().MainModule?.FileName;
        return string.IsNullOrWhiteSpace(processPath) ? string.Empty : Path.GetFullPath(processPath);
    }

}
