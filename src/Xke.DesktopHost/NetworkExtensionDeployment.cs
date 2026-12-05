using System.IO;
using System.IO.Compression;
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

    public static INetworkExtensionHost CreateHost(string applicationDirectory, string dataRootDirectory)
        => new ReloadableNetworkExtensionHost(applicationDirectory, dataRootDirectory);

    private sealed class ReloadableNetworkExtensionHost : INetworkExtensionHost
    {
        private readonly string _applicationDirectory;
        private readonly string _dataRootDirectory;
        private readonly object _sync = new();
        private INetworkExtension? _current;

        public ReloadableNetworkExtensionHost(string applicationDirectory, string dataRootDirectory)
        {
            _applicationDirectory = applicationDirectory;
            _dataRootDirectory = dataRootDirectory;
            _current = TryLoad(_applicationDirectory, _dataRootDirectory);
        }

        public INetworkExtension? Current
        {
            get { lock (_sync) return _current; }
        }

        public NetworkExtensionStatusInfo InspectForStudent(string studentId)
        {
            var extDir = FindExistingComponentDir();
            if (extDir is null)
            {
                return new NetworkExtensionStatusInfo("none", string.Empty);
            }

            var hasNative = File.Exists(Path.Combine(extDir, "Xke.NetworkExtension.Native.dll"));
            var current = Current;
            if (current is null)
            {
                return hasNative
                    ? new NetworkExtensionStatusInfo("invalid", "扩展组件校验或加载失败")
                    : new NetworkExtensionStatusInfo("incomplete", "扩展组件不完整，缺少原生依赖");
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(studentId) && current.IsAuthorized(studentId))
                {
                    return new NetworkExtensionStatusInfo("ready", string.Empty);
                }
            }
            catch
            {
                return new NetworkExtensionStatusInfo("invalid", "扩展组件校验异常");
            }

            return hasNative
                ? new NetworkExtensionStatusInfo("unauthorized", "扩展未适配当前学号")
                : new NetworkExtensionStatusInfo("incomplete", "扩展组件不完整，缺少原生依赖");
        }

        public Task<NetworkExtensionImportResult> ImportAsync(string fileName, byte[] content, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetDir = Path.Combine(Path.GetFullPath(_dataRootDirectory), "components", "net-extension");
            Directory.CreateDirectory(targetDir);

            var cleanName = Path.GetFileName(fileName.Trim());
            var ext = Path.GetExtension(cleanName);
            try
            {
                if (string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase))
                {
                    using var ms = new MemoryStream(content, writable: false);
                    using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
                    var importedAny = false;
                    foreach (var entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            continue;
                        }
                        if (!string.Equals(entry.Name, "Xke.NetworkExtension.dll", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(entry.Name, "Xke.NetworkExtension.Native.dll", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (entry.Length <= 0 || entry.Length > 16 * 1024 * 1024)
                        {
                            return Task.FromResult(new NetworkExtensionImportResult(false, "invalid", "扩展压缩包内文件大小无效"));
                        }

                        var destPath = Path.Combine(targetDir, entry.Name);
                        using var entryStream = entry.Open();
                        using var outStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
                        entryStream.CopyTo(outStream);
                        importedAny = true;
                    }

                    if (!importedAny)
                    {
                        return Task.FromResult(new NetworkExtensionImportResult(false, "invalid", "压缩包内未找到有效的扩展 DLL"));
                    }
                }
                else if (string.Equals(cleanName, "Xke.NetworkExtension.dll", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cleanName, "Xke.NetworkExtension.Native.dll", StringComparison.OrdinalIgnoreCase))
                {
                    var destPath = Path.Combine(targetDir, cleanName);
                    File.WriteAllBytes(destPath, content);
                }
                else
                {
                    return Task.FromResult(new NetworkExtensionImportResult(false, "invalid", "仅支持导入扩展 .zip 或对应 .dll 文件"));
                }
            }
            catch (InvalidDataException)
            {
                return Task.FromResult(new NetworkExtensionImportResult(false, "invalid", "压缩包格式无效，无法读取"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Task.FromResult(new NetworkExtensionImportResult(false, "invalid", "组件正在使用中，请退出重启软件后再替换"));
            }

            lock (_sync)
            {
                _current = TryLoad(_applicationDirectory, _dataRootDirectory);
            }

            var status = InspectForStudent(string.Empty);
            return Task.FromResult(new NetworkExtensionImportResult(true, status.Status, status.Notice));
        }

        private string? FindExistingComponentDir()
        {
            foreach (var root in new[] { _dataRootDirectory, _applicationDirectory })
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }
                var dir = Path.Combine(Path.GetFullPath(root), "components", "net-extension");
                if (IsRegularPath(dir) && IsRegularFile(Path.Combine(dir, "Xke.NetworkExtension.dll")))
                {
                    return dir;
                }
            }

            return null;
        }
    }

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
