using System.IO;
using System.Security.Cryptography;
using Xke.Contracts.Network;
using Xunit;

namespace Xke.DesktopHost.Tests;

public sealed class TestDropInNetworkExtension : INetworkExtension
{
    public string Id => "xke.net-extension.test-stub";
    public bool IsAuthorized(string studentId) => true;
    public IReadOnlyList<string> ParseProfiles(string? raw) => [];
    public string CleanMac(string? raw) => string.Empty;
    public string FormatMac(string? hex) => string.Empty;
    public string MaskProfile(string? profile) => string.Empty;
    public bool IsValidGateway(string? gateway) => true;
    public Uri? ResolveGatewayUri(string? gateway, string portalUrl) => null;
    public Task<NetworkExtensionConnectResult> ConnectAsync(NetworkExtensionConnectContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(new NetworkExtensionConnectResult(false, "stub", null, null, []));
    public Task<bool> DisconnectAsync(NetworkExtensionDisconnectContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}

public sealed class NetworkExtensionDeploymentTests
{
    [Fact]
    public void ReturnsNullWhenDropInComponentIsAbsent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "xke-ext-absent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.Null(NetworkExtensionDeployment.TryLoad(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LoadsExtensionWhenDropInDllIsPresentAndEnforcesOptionalShaPin()
    {
        var pluginDll = typeof(TestDropInNetworkExtension).Assembly.Location;
        var tempDir = Path.Combine(Path.GetTempPath(), "xke-ext-dropin-" + Guid.NewGuid().ToString("N"));
        var targetDir = Path.Combine(tempDir, "components", "net-extension");
        Directory.CreateDirectory(targetDir);
        var targetDll = Path.Combine(targetDir, "Xke.NetworkExtension.dll");
        File.Copy(pluginDll, targetDll, overwrite: true);

        try
        {
            var actualHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(targetDll))).ToLowerInvariant();
            var loaded = NetworkExtensionDeployment.TryLoad(tempDir, trustedSha256: null);
            Assert.NotNull(loaded);
            Assert.Equal("xke.net-extension.test-stub", loaded!.Id);
            Assert.Empty(loaded.ParseProfiles(null));

            var pinned = NetworkExtensionDeployment.TryLoad(tempDir, new[] { actualHash });
            Assert.NotNull(pinned);

            var mismatched = NetworkExtensionDeployment.TryLoad(tempDir, new[] { new string('0', 64) });
            Assert.Null(mismatched);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LoadsExtensionFromPersistentDataRootWhenAbsentFromApplicationDirectory()
    {
        var pluginDll = typeof(TestDropInNetworkExtension).Assembly.Location;
        var appDir = Path.Combine(Path.GetTempPath(), "xke-ext-app-" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(Path.GetTempPath(), "xke-ext-data-" + Guid.NewGuid().ToString("N"));
        var targetDir = Path.Combine(dataDir, "components", "net-extension");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(targetDir);
        File.Copy(pluginDll, Path.Combine(targetDir, "Xke.NetworkExtension.dll"), overwrite: true);

        try
        {
            var loaded = NetworkExtensionDeployment.TryLoad(appDir, dataDir);
            Assert.NotNull(loaded);
            Assert.Equal("xke.net-extension.test-stub", loaded!.Id);
        }
        finally
        {
            Directory.Delete(appDir, recursive: true);
            Directory.Delete(dataDir, recursive: true);
        }
    }
}
