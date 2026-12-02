using System.IO;
using Xunit;

namespace Xke.DesktopHost.Tests;

public sealed class BandwidthDeploymentTests
{
    [Fact]
    public void ReturnsNullWhenPinIsMissingOrFilesAreAbsent()
    {
        var tempApp = Path.Combine(Path.GetTempPath(), "xke-bw-app-" + Guid.NewGuid().ToString("N"));
        var tempData = Path.Combine(Path.GetTempPath(), "xke-bw-data-" + Guid.NewGuid().ToString("N"));
        var dir = Path.Combine(tempApp, "components", "bandwidth");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(tempData);
        File.WriteAllText(Path.Combine(dir, "Xke.BandwidthHost.exe"), "synthetic");

        try
        {
            Assert.Null(BandwidthDeployment.Resolve(tempApp, tempData, trustedSha256: null));
            Assert.Null(BandwidthDeployment.Resolve(tempApp, tempData, new[] { "invalid-pin" }));

            var pin = new string('a', 64);
            var resolved = BandwidthDeployment.Resolve(tempApp, tempData, new[] { pin });
            Assert.NotNull(resolved);
            Assert.Equal(Path.Combine(tempData, ".desktop", "bandwidth"), resolved!.DataDirectory);
            Assert.Equal(pin, resolved.ExpectedSha256);

            // Any extra/unexpected file in components/bandwidth invalidates trust.
            File.WriteAllText(Path.Combine(dir, "extra.dll"), "untrusted");
            Assert.Null(BandwidthDeployment.Resolve(tempApp, tempData, new[] { pin }));
        }
        finally
        {
            Directory.Delete(tempApp, recursive: true);
            Directory.Delete(tempData, recursive: true);
        }
    }
}
