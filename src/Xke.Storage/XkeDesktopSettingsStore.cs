using Xke.Contracts.Models;
using Xke.Security;

namespace Xke.Storage;

public sealed class XkeDesktopSettingsStore
{
    private readonly XkeDataRoot _root;
    private readonly LocalEncryptedFileStore _encrypted = new();

    public XkeDesktopSettingsStore(XkeDataRoot root)
    {
        _root = root;
    }

    public string SettingsPath => _root.DesktopSettingsPath;

    public DesktopSettingsDocument Load(bool allowFallback = true)
    {
        if (!File.Exists(SettingsPath)) return CreateDefault();
        try
        {
            return Normalize(_encrypted.ReadJson<DesktopSettingsDocument>(SettingsPath)
                ?? throw new InvalidDataException("桌面设置为空。"));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or FormatException or System.Text.Json.JsonException or InvalidOperationException)
        {
            if (!allowFallback) throw new InvalidOperationException("桌面设置无法读取，已保留原文件。", ex);
            return CreateDefault();
        }
    }

    public string Save(DesktopSettingsDocument settings)
    {
        var normalized = Normalize(settings);
        // The DPAPI purpose must refer to the final path, not the temporary file.
        AtomicFile.Write(SettingsPath, temp => _encrypted.WriteJson(temp, normalized, Path.GetFullPath(SettingsPath).Replace('\\', '/')));
        return _root.RelativePath(SettingsPath);
    }

    public static DesktopSettingsDocument CreateDefault()
    {
        return new DesktopSettingsDocument
        {
            AutoUpdateEnabled = true,
            LaunchAtStartup = false,
            SilentStartup = false,
            CloseToTray = true,
        };
    }

    public static DesktopSettingsDocument Normalize(DesktopSettingsDocument? raw)
    {
        var current = raw ?? CreateDefault();
        var launchAtStartup = current.LaunchAtStartup;
        return new DesktopSettingsDocument
        {
            AutoUpdateEnabled = current.AutoUpdateEnabled,
            LaunchAtStartup = launchAtStartup,
            SilentStartup = launchAtStartup && current.SilentStartup,
            CloseToTray = current.CloseToTray,
        };
    }
}
