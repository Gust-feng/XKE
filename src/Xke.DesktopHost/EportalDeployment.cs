using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Xke.Contracts.Network;

namespace Xke.DesktopHost;

internal static class EportalDeployment
{
    internal const string MetadataKey = "Xke.CampusEportal.Sha256";

    public static ICampusEportalExtension? TryLoad(string applicationDirectory)
    {
        var pins = typeof(EportalDeployment).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(attr => string.Equals(attr.Key, MetadataKey, StringComparison.Ordinal))
            .Select(attr => attr.Value);
        return TryLoad(applicationDirectory, pins);
    }

    internal static ICampusEportalExtension? TryLoad(string applicationDirectory, IEnumerable<string?>? trustedSha256)
    {
        if (string.IsNullOrWhiteSpace(applicationDirectory))
        {
            return null;
        }

        var appBase = Path.GetFullPath(applicationDirectory);
        var componentsRoot = Path.Combine(appBase, "components");
        var componentDir = Path.Combine(componentsRoot, "campus-eportal");
        var dllPath = Path.Combine(componentDir, "Xke.CampusEportal.dll");

        if (!IsRegularPath(componentsRoot) || !IsRegularPath(componentDir) || !IsRegularFile(dllPath))
        {
            return null;
        }

        var pins = (trustedSha256 ?? [])
            .Select(value => (value ?? string.Empty).Trim().ToLowerInvariant())
            .Where(value => value.Length == 64 && value.All(IsHex))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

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

            var context = new EportalLoadContext();
            var assembly = context.LoadFromStream(stream);
            var targetType = assembly.GetTypes().FirstOrDefault(t =>
                t is { IsClass: true, IsAbstract: false, IsPublic: true }
                && typeof(ICampusEportalExtension).IsAssignableFrom(t)
                && t.GetConstructor(Type.EmptyTypes) is not null);

            return targetType is null ? null : Activator.CreateInstance(targetType) as ICampusEportalExtension;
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

    private sealed class EportalLoadContext() : AssemblyLoadContext("xke-campus-eportal", isCollectible: false)
    {
        protected override Assembly? Load(AssemblyName assemblyName) => null;
    }
}
