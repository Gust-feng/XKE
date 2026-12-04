using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Xke.Contracts.Network;

namespace Xke.DesktopHost;

internal static class NetworkExtensionDeployment
{
    internal const string MetadataKey = "Xke.NetworkExtension.Sha256";

    public static INetworkExtension? TryLoad(string applicationDirectory, string? dataRootDirectory = null)
    {
        var pins = typeof(NetworkExtensionDeployment).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(attr => string.Equals(attr.Key, MetadataKey, StringComparison.Ordinal))
            .Select(attr => attr.Value);
        return TryLoad(applicationDirectory, pins, dataRootDirectory);
    }

    internal static INetworkExtension? TryLoad(
        string applicationDirectory,
        IEnumerable<string?>? trustedSha256,
        string? dataRootDirectory = null)
    {
        var pins = (trustedSha256 ?? [])
            .Select(value => (value ?? string.Empty).Trim().ToLowerInvariant())
            .Where(value => value.Length == 64 && value.All(IsHex))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // Check persistent data root first so Velopack updates to applicationDirectory do not erase drop-in extensions.
        foreach (var root in new[] { dataRootDirectory, applicationDirectory })
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            var loaded = TryLoadFromRoot(root, pins);
            if (loaded is not null)
            {
                return loaded;
            }
        }

        return null;
    }

    private static INetworkExtension? TryLoadFromRoot(string rootDirectory, string[] pins)
    {
        var baseDir = Path.GetFullPath(rootDirectory);
        var componentsRoot = Path.Combine(baseDir, "components");
        var componentDir = Path.Combine(componentsRoot, "net-extension");
        var dllPath = Path.Combine(componentDir, "Xke.NetworkExtension.dll");

        if (!IsRegularPath(componentsRoot) || !IsRegularPath(componentDir) || !IsRegularFile(dllPath))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (pins.Length > 0)
            {
                var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                if (!pins.Contains(hash, StringComparer.Ordinal))
                {
                    return null;
                }

                stream.Position = 0;
            }

            var context = new NetworkExtensionLoadContext(componentDir);
            var assembly = context.LoadFromStream(stream);
            var targetType = assembly.GetTypes().FirstOrDefault(t =>
                t is { IsClass: true, IsAbstract: false, IsPublic: true }
                && typeof(INetworkExtension).IsAssignableFrom(t)
                && t.GetConstructor(Type.EmptyTypes) is not null);

            return targetType is null ? null : Activator.CreateInstance(targetType) as INetworkExtension;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ReflectionTypeLoadException)
        {
            return null;
        }
    }

    private static bool IsRegularPath(string path)
    {
        if (!Directory.Exists(path))
        {
            return false;
        }

        var attrs = File.GetAttributes(path);
        return (attrs & FileAttributes.ReparsePoint) == 0;
    }

    private static bool IsRegularFile(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        var attrs = File.GetAttributes(path);
        return (attrs & FileAttributes.ReparsePoint) == 0;
    }

    private static bool IsHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f');

    private sealed class NetworkExtensionLoadContext(string componentDirectory) : AssemblyLoadContext("xke-net-extension", isCollectible: false)
    {
        protected override Assembly? Load(AssemblyName assemblyName) => null;

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            var fileName = unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? unmanagedDllName
                : unmanagedDllName + ".dll";
            var candidate = Path.Combine(componentDirectory, fileName);
            return File.Exists(candidate) ? LoadUnmanagedDllFromPath(candidate) : nint.Zero;
        }
    }
}
