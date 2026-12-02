using System.IO;
using System.Reflection;
using Xke.WebHost.Bandwidth;

namespace Xke.DesktopHost;

internal static class BandwidthDeployment
{
    internal const string MetadataKey = "Xke.Bandwidth.Sha256";

    public static BandwidthComponentOptions? Resolve(string applicationDirectory, string dataRootDirectory)
    {
        var pins = typeof(BandwidthDeployment).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(attr => string.Equals(attr.Key, MetadataKey, StringComparison.Ordinal))
            .Select(attr => attr.Value);
        return Resolve(applicationDirectory, dataRootDirectory, pins);
    }

    internal static BandwidthComponentOptions? Resolve(
        string applicationDirectory,
        string dataRootDirectory,
        IEnumerable<string?>? trustedSha256)
    {
        if (string.IsNullOrWhiteSpace(applicationDirectory) || string.IsNullOrWhiteSpace(dataRootDirectory))
        {
            return null;
        }

        var pin = (trustedSha256 ?? [])
            .Select(value => (value ?? string.Empty).Trim().ToLowerInvariant())
            .Where(value => value.Length == 64 && value.All(IsHex))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (pin.Length != 1)
        {
            return null;
        }

        var appBase = Path.GetFullPath(applicationDirectory);
        var componentsRoot = Path.Combine(appBase, "components");
        var componentDir = Path.Combine(componentsRoot, "bandwidth");
        var exePath = Path.Combine(componentDir, "Xke.BandwidthHost.exe");
        if (!IsRegularDirectory(componentsRoot) || !IsRegularDirectory(componentDir) || !IsRegularFile(exePath))
        {
            return null;
        }

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(componentDir))
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0 || (attrs & FileAttributes.Directory) != 0)
                {
                    return null;
                }

                var name = Path.GetFileName(entry);
                if (!string.Equals(name, "Xke.BandwidthHost.exe", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(name, "component.json", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var dataDir = Path.Combine(Path.GetFullPath(dataRootDirectory), ".desktop", "bandwidth");
        return new BandwidthComponentOptions(componentDir, exePath, dataDir, pin[0]);
    }

    private static bool IsRegularDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return false;
        }

        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    }

    private static bool IsRegularFile(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    }

    private static bool IsHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f');
}
