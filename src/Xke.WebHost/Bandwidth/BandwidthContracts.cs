using System.Text.Json;

namespace Xke.WebHost.Bandwidth;

public sealed record BandwidthComponentOptions(
    string ComponentDirectory,
    string ExecutablePath,
    string DataDirectory,
    string ExpectedSha256);

public interface IBandwidthComponentClient : IAsyncDisposable
{
    Task<JsonElement> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<JsonElement> GetConfigAsync(CancellationToken cancellationToken = default);
    Task<JsonElement> SaveConfigAsync(JsonElement config, CancellationToken cancellationToken = default);
    Task<JsonElement> CheckAsync(string? interfaceName, string[]? ips, CancellationToken cancellationToken = default);
    Task<JsonElement> StartAsync(bool replaceExistingProxy, CancellationToken cancellationToken = default);
    Task<JsonElement> StopAsync(CancellationToken cancellationToken = default);
    Task<JsonElement> SetSystemProxyAsync(bool enabled, bool replaceExistingProxy, CancellationToken cancellationToken = default);
    Task<JsonElement> ApplyAddressesAsync(string interfaceName, string[] ips, CancellationToken cancellationToken = default);
    Task<JsonElement> CleanAddressesAsync(string interfaceName, CancellationToken cancellationToken = default);
}
