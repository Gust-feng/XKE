namespace Xke.Contracts.Network;

public sealed record NetworkExtensionConnectContext(
    string Gateway,
    string PortalUrl,
    string LocalIp,
    string ProfilesText,
    string MacOverride,
    string LastOkProfile,
    Func<CancellationToken, Task<bool>> ProbeInternetAsync,
    Func<string, HttpMethod, CancellationToken, Task<(int StatusCode, string Body)>> HttpSendAsync,
    Action? ValidateBeforeRequest = null);

public sealed record NetworkExtensionConnectResult(
    bool Connected,
    string Message,
    string? SelectedProfile,
    string? SelectedMac,
    IReadOnlyList<Dictionary<string, object?>> Attempts);

public sealed record NetworkExtensionDisconnectContext(
    string Gateway,
    string PortalUrl,
    string LocalIp,
    string Profile,
    Func<string, HttpMethod, CancellationToken, Task<(int StatusCode, string Body)>> HttpSendAsync);

public interface INetworkExtension
{
    string Id { get; }
    bool IsAuthorized(string studentId);
    IReadOnlyList<string> ParseProfiles(string? raw);
    string CleanMac(string? raw);
    string FormatMac(string? hex);
    string MaskProfile(string? profile);
    bool IsValidGateway(string? gateway);
    Uri? ResolveGatewayUri(string? gateway, string portalUrl);
    Task<NetworkExtensionConnectResult> ConnectAsync(NetworkExtensionConnectContext context, CancellationToken cancellationToken = default);
    Task<bool> DisconnectAsync(NetworkExtensionDisconnectContext context, CancellationToken cancellationToken = default);
}

public sealed record NetworkExtensionStatusInfo(string Status, string Notice);

public sealed record NetworkExtensionImportResult(bool Ok, string Status, string Notice);

public interface INetworkExtensionHost
{
    INetworkExtension? Current { get; }
    NetworkExtensionStatusInfo InspectForStudent(string studentId);
    Task<NetworkExtensionImportResult> ImportAsync(string fileName, byte[] content, CancellationToken cancellationToken = default);
}
