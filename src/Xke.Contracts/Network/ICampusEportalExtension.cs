namespace Xke.Contracts.Network;

public sealed record EportalConnectContext(
    string Gateway,
    string PortalUrl,
    string LocalIp,
    string AccountsText,
    string MacOverride,
    string LastOkAccount,
    Func<CancellationToken, Task<bool>> ProbeInternetAsync,
    Func<string, HttpMethod, CancellationToken, Task<(int StatusCode, string Body)>> HttpSendAsync,
    Action? ValidateBeforeRequest = null);

public sealed record EportalConnectResult(
    bool Connected,
    string Message,
    string? SelectedAccount,
    string? SelectedMac,
    IReadOnlyList<Dictionary<string, object?>> Attempts);

public sealed record EportalDisconnectContext(
    string Gateway,
    string PortalUrl,
    string LocalIp,
    string Account,
    Func<string, HttpMethod, CancellationToken, Task<(int StatusCode, string Body)>> HttpSendAsync);

public interface ICampusEportalExtension
{
    string Id { get; }
    IReadOnlyList<string> ParseAccountPool(string? raw);
    string CleanMac(string? raw);
    string FormatMac(string? hex);
    string MaskAccount(string? account);
    bool IsValidGateway(string? gateway);
    Uri? ResolveGatewayUri(string? gateway, string portalUrl);
    Task<EportalConnectResult> ConnectAsync(EportalConnectContext context, CancellationToken cancellationToken = default);
    Task<bool> DisconnectAsync(EportalDisconnectContext context, CancellationToken cancellationToken = default);
}
