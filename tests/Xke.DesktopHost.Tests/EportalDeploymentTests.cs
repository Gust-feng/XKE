using System.IO;
using System.Security.Cryptography;
using Xke.Contracts.Network;
using Xunit;

namespace Xke.DesktopHost.Tests;

public sealed class TestDropInEportalExtension : ICampusEportalExtension
{
    public string Id => "xke.campus-eportal.test-stub";
    public IReadOnlyList<string> ParseAccountPool(string? raw) => [];
    public string CleanMac(string? raw) => string.Empty;
    public string FormatMac(string? hex) => string.Empty;
    public string MaskAccount(string? account) => string.Empty;
    public bool IsValidGateway(string? gateway) => true;
    public Uri? ResolveGatewayUri(string? gateway, string portalUrl) => null;
    public Task<EportalConnectResult> ConnectAsync(EportalConnectContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(new EportalConnectResult(false, "stub", null, null, []));
    public Task<bool> DisconnectAsync(EportalDisconnectContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}

public sealed class EportalDeploymentTests
{
    [Fact]
    public void ReturnsNullWhenDropInComponentIsAbsent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "xke-eportal-absent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.Null(EportalDeployment.TryLoad(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LoadsExtensionWhenDropInDllIsPresentAndEnforcesOptionalShaPin()
    {
        var pluginDll = typeof(TestDropInEportalExtension).Assembly.Location;
        var tempDir = Path.Combine(Path.GetTempPath(), "xke-eportal-dropin-" + Guid.NewGuid().ToString("N"));
        var targetDir = Path.Combine(tempDir, "components", "campus-eportal");
        Directory.CreateDirectory(targetDir);
        var targetDll = Path.Combine(targetDir, "Xke.CampusEportal.dll");
        File.Copy(pluginDll, targetDll, overwrite: true);

        try
        {
            var actualHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(targetDll))).ToLowerInvariant();
            var loaded = EportalDeployment.TryLoad(tempDir, trustedSha256: null);
            Assert.NotNull(loaded);
            Assert.Equal("xke.campus-eportal.test-stub", loaded!.Id);
            Assert.Empty(loaded.ParseAccountPool(null));

            var pinned = EportalDeployment.TryLoad(tempDir, new[] { actualHash });
            Assert.NotNull(pinned);

            var mismatched = EportalDeployment.TryLoad(tempDir, new[] { new string('0', 64) });
            Assert.Null(mismatched);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
