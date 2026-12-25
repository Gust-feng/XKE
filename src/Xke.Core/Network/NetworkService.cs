using AngleSharp.Html.Parser;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xke.Contracts.Enums;
using Xke.Contracts.Models;
using Xke.Contracts.Network;
using Xke.Contracts.Requests;
using Xke.Contracts.Responses;
using Xke.Core.Auth;
using Xke.Storage;

namespace Xke.Core.Network;

public sealed class NetworkService : INetworkMaintenance, IDisposable
{
    private static readonly string[] ProviderKeys = ["campus", "telecom", "unicom", "mobile"];
    private static readonly (string Host, int Port)[] TcpFallbackEndpoints =
    [
        ("223.5.5.5", 443),
        ("183.60.118.213", 443),
    ];
    private static readonly Regex IpConfigHeaderPattern = new(@"^(?<prefix>.*?(?:adapter|适配器))\s+(?<name>[^:]+):\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly SemaphoreSlim _maintenanceGate = new(1, 1);
    private readonly XkeDataRoot _dataRoot;
    private readonly HttpClient _httpClient;
    private readonly INetworkCommandExecutor _commandExecutor;
    private readonly Func<string?>? _activeSession;
    private readonly INetworkExtension? _extension;
    private readonly INetworkExtensionHost? _extensionHost;
    private readonly Func<string, int, CancellationToken, Task<bool>> _tcpProbe;

    public NetworkService(
        XkeDataRoot dataRoot,
        HttpClient httpClient,
        INetworkCommandExecutor commandExecutor,
        Func<string?>? activeSession = null,
        INetworkExtension? extension = null,
        Func<string, int, CancellationToken, Task<bool>>? tcpFallbackProbe = null,
        INetworkExtensionHost? extensionHost = null)
    {
        _dataRoot = dataRoot;
        _httpClient = httpClient;
        _commandExecutor = commandExecutor;
        _activeSession = activeSession;
        _extension = extension;
        _extensionHost = extensionHost;
        _tcpProbe = tcpFallbackProbe ?? DefaultTcpProbeAsync;
    }

    private INetworkExtension? ActiveExtension => _extensionHost?.Current ?? _extension;

    private bool IsExtensionAuthorized(NetworkContext context)
    {
        var ext = ActiveExtension;
        return ext is not null && SafeIsAuthorized(ext, context.StudentStore.StudentId);
    }

    private static bool SafeIsAuthorized(INetworkExtension extension, string studentId)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(studentId) && extension.IsAuthorized(studentId);
        }
        catch
        {
            return false;
        }
    }

    public (string Message, NetworkConfigPayload Payload) GetConfig(string sessionId)
    {
        var context = LoadContext(sessionId);
        return ("校园网配置已加载", BuildConfigPayload(context));
    }

    public (string Message, NetworkConfigPayload Payload) SaveConfig(
        string sessionId,
        NetworkConfigRequest request)
    {
        var context = LoadContext(sessionId);
        AuthSettingsCatalog.ValidateNetworkPatch(request);
        var ext = ActiveExtension;
        var extensionActive = IsExtensionAuthorized(context);
        if (extensionActive && ext is not null)
        {
            if (request.Gateway is not null && !ext.IsValidGateway(request.Gateway))
                throw new NetworkException(400, "网关地址格式无效");

            if (request.MacOverride is not null && !string.IsNullOrWhiteSpace(request.MacOverride)
                && ext.CleanMac(request.MacOverride).Length != 12)
                throw new NetworkException(400, "MAC 地址需为 12 位十六进制字符");
        }

        var editsExtension = request.ExtensionEnabled.HasValue || request.ExtensionProfiles is not null
            || request.Gateway is not null || request.MacOverride is not null;
        if (editsExtension && !extensionActive)
            throw new NetworkException(400, "当前账号无法使用此扩展");

        var edits = new (string Provider, string Account, string Password)[]
        {
            ("campus", request.CampusAccount, request.CampusPassword),
            ("telecom", request.TelecomAccount, request.TelecomPassword),
            ("unicom", request.UnicomAccount, request.UnicomPassword),
            ("mobile", request.MobileAccount, request.MobilePassword),
        }.Where(edit => !string.IsNullOrWhiteSpace(edit.Account) || !string.IsNullOrEmpty(edit.Password)).ToArray();

        return context.StudentStore.CommitNetworkSettings(edits.Select(edit => edit.Provider), editsExtension, () =>
        {
            context.StudentStore.UpdatePreferences(current => AuthSettingsCatalog.Apply(
                current ?? context.Settings, new PreferencesRequest { Network = request }));
            foreach (var edit in edits)
                SaveProviderCredential(context.StudentStore, edit.Provider, edit.Account, edit.Password);
            if (editsExtension && ext is not null)
            {
                var currentExt = context.StudentStore.NetworkCredentials().LoadNetworkExtension() ?? new StoredNetworkExtensionDocument();
                var changedGateway = request.Gateway is not null && request.Gateway.Trim() != currentExt.Gateway;
                var nextMac = request.MacOverride is null
                    ? currentExt.MacOverride
                    : string.IsNullOrWhiteSpace(request.MacOverride) ? string.Empty : ext.CleanMac(request.MacOverride);
                context.StudentStore.NetworkCredentials().SaveNetworkExtension(new StoredNetworkExtensionDocument
                {
                    Enabled = request.ExtensionEnabled ?? currentExt.Enabled,
                    ProfilesText = request.ExtensionProfiles ?? currentExt.ProfilesText,
                    Gateway = request.Gateway?.Trim() ?? currentExt.Gateway,
                    MacOverride = nextMac,
                    LastOkProfile = currentExt.LastOkProfile,
                    LastConnectedIp = changedGateway ? string.Empty : currentExt.LastConnectedIp,
                    LastConnectedMac = changedGateway ? string.Empty : currentExt.LastConnectedMac,
                    UpdatedAt = DateTimeOffset.Now.ToString("O"),
                });
            }

            var refreshed = LoadContext(sessionId);
            return ("校园网配置已保存", BuildConfigPayload(refreshed));
        });
    }

    public async Task<(string Message, NetworkStatusPayload Payload)> GetStatusAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var context = LoadContext(sessionId);
        var status = await DetectStatusAsync(context, cancellationToken).ConfigureAwait(false);
        return ("校园网状态已刷新", status);
    }

    public async Task<(string Message, NetworkStatusPayload Payload)> DisconnectAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        await _maintenanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = LoadContext(sessionId);
            var extDoc = context.StudentStore.NetworkCredentials().LoadNetworkExtension() ?? new StoredNetworkExtensionDocument();
            if (!extDoc.Enabled || !IsExtensionAuthorized(context))
                throw new NetworkException(501, "当前认证模式暂不支持断开校园网");

            var revision = ConfigurationRevision(context, false);
            var before = await DetectStatusAsync(context, cancellationToken).ConfigureAwait(false);
            if (ConfigurationRevision(LoadContext(sessionId), false) != revision)
                throw new NetworkException(409, "配置已变更，请刷新连接状态");
            var localIp = ResolveLocalIp(before);
            var account = Text(before.Portal.GetValueOrDefault("online_user"));
            if (string.IsNullOrWhiteSpace(account) && localIp == extDoc.LastConnectedIp)
                account = extDoc.LastOkProfile;
            if (!before.DisconnectSupported || string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(localIp))
                throw new NetworkException(400, "当前未记录可注销的校园网会话");

            var disconnected = await ActiveExtension!.DisconnectAsync(new NetworkExtensionDisconnectContext(
                extDoc.Gateway, context.Settings.Network.PortalUrl, localIp, account, SendHttpForExtensionAsync), cancellationToken).ConfigureAwait(false);
            if (!disconnected) throw new NetworkException(502, "校园网注销请求未成功，请刷新确认");
            if (ConfigurationRevision(LoadContext(sessionId), false) != revision)
                throw new NetworkException(409, "配置已变更，请刷新连接状态");

            context.StudentStore.NetworkCredentials().SaveNetworkExtension(new StoredNetworkExtensionDocument
            {
                Enabled = true,
                ProfilesText = extDoc.ProfilesText,
                Gateway = extDoc.Gateway,
                MacOverride = extDoc.MacOverride,
                LastOkProfile = extDoc.LastOkProfile,
                LastConnectedIp = string.Empty,
                LastConnectedMac = string.Empty,
                UpdatedAt = DateTimeOffset.Now.ToString("O"),
            });

            var refreshed = LoadContext(sessionId);
            var status = await DetectStatusAsync(refreshed, cancellationToken).ConfigureAwait(false);
            var msg = status.InternetConnected ? "已发送注销请求，请刷新确认" : "校园网已断开";
            var finalStatus = status with { Action = "disconnect", Message = msg };
            new XkeActivityLogStore(_dataRoot).TryRecord(context.StudentStore, status.InternetConnected ? ActivityKind.NetworkDisconnectRequested : ActivityKind.NetworkDisconnected, ActivityOrigin.OnDemand);
            return (msg, finalStatus);
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    public Task<(string Message, NetworkStatusPayload Payload)> MaintainAsync(
        string sessionId, NetworkActionRequest request, CancellationToken cancellationToken = default)
        => RunMaintenanceAsync(sessionId, request, background: false, cancellationToken);

    public Task<(string Message, NetworkStatusPayload Payload)> MaintainInBackgroundAsync(
        string sessionId, CancellationToken cancellationToken = default)
        => RunMaintenanceAsync(sessionId, new NetworkActionRequest { Force = false }, background: true, cancellationToken);

    private async Task<(string Message, NetworkStatusPayload Payload)> RunMaintenanceAsync(
        string sessionId, NetworkActionRequest request, bool background, CancellationToken cancellationToken)
    {
        await _maintenanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await MaintainCoreAsync(sessionId, request, background, cancellationToken).ConfigureAwait(false);
            var payload = result.Payload;
            var origin = background ? ActivityOrigin.Background : ActivityOrigin.OnDemand;
            var log = new XkeActivityLogStore(_dataRoot);
            if (!string.IsNullOrWhiteSpace(payload.OperationError)) log.TryRecordSession(sessionId, ActivityKind.NetworkFailed, origin);
            else if (payload.CampusConnected && payload.InternetConnected && payload.Action is "heartbeat" or "extension") log.TryRecordSession(sessionId, ActivityKind.NetworkRestored, origin);
            else if (!background && payload.InternetConnected) log.TryRecordSession(sessionId, ActivityKind.NetworkOnline, origin);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NetworkException { StatusCode: 409 })
        {
            new XkeActivityLogStore(_dataRoot).TryRecordSession(sessionId, ActivityKind.NetworkFailed, background ? ActivityOrigin.Background : ActivityOrigin.OnDemand);
            throw;
        }
        finally { _maintenanceGate.Release(); }
    }

    public void Dispose() => _maintenanceGate.Dispose();

    private async Task<(string Message, NetworkStatusPayload Payload)> MaintainCoreAsync(
        string sessionId, NetworkActionRequest request, bool background, CancellationToken cancellationToken)
    {
        var context = LoadContext(sessionId);
        var settings = context.Settings.Network;
        var provider = NormalizeProvider(settings.Provider);
        var revision = ConfigurationRevision(context, background);
        void Validate(NetworkLoginCredentials? expectedCredentials = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = LoadContext(sessionId); // Logout invalidates work that has not sent its next request.
            if (background && _activeSession is not null && _activeSession() != sessionId
                || current.StudentStore.StudentId != context.StudentStore.StudentId
                || background && !current.Settings.Network.HeartbeatEnabled
                || ConfigurationRevision(current, background) != revision)
                throw new NetworkException(409, "网络设置已变更，本次维护已取消");
            if (expectedCredentials is not null)
            {
                var currentCredentials = ResolveLoginCredentials(current, provider);
                if (currentCredentials.Account != expectedCredentials.Account || currentCredentials.Password != expectedCredentials.Password)
                    throw new NetworkException(409, "网络凭据已变更，本次维护已取消");
            }
        }
        Validate();
        var status = await DetectStatusAsync(context, cancellationToken).ConfigureAwait(false);
        Validate();
        status = WithMaintainFields(status, provider, "none", [], string.Empty);
        if (status.InternetConnected && !request.Force)
        {
            var message = "外网访问正常，无需认证";
            status = WithMaintainFields(status, provider, "none", [], message);
            RecordNetworkAuth(context.StudentStore, provider, context.Session.User, true, status, [], message);
            return (message, status);
        }
        if (!status.CampusConnected)
        {
            var message = "未接入校园网或认证门户不可达，未发送账号密码";
            status = WithMaintainFields(status, provider, "none", [], message) with { OperationError = message };
            RecordNetworkAuth(context.StudentStore, provider, context.Session.User, false, status, [], message);
            return (message, status);
        }

        if (IsExtensionAuthorized(context))
        {
            var extDoc = context.StudentStore.NetworkCredentials().LoadNetworkExtension() ?? new StoredNetworkExtensionDocument();
            if (extDoc.Enabled)
            {
                if (background)
                {
                    var message = "扩展模式需手动点击开启，未自动连接";
                    status = WithMaintainFields(status, provider, "none", [], message);
                    RecordNetworkAuth(context.StudentStore, provider, context.Session.User, false, status, [], message);
                    return (message, status);
                }
                if (!request.Force)
                {
                    var message = "扩展模式请在连接设置中点击「开启」";
                    status = WithMaintainFields(status, provider, "none", [], message) with { OperationError = message };
                    RecordNetworkAuth(context.StudentStore, provider, context.Session.User, false, status, [], message);
                    return (message, status);
                }
                return await MaintainWithExtensionAsync(context, settings, provider, extDoc, revision, sessionId, background, cancellationToken).ConfigureAwait(false);
            }
        }

        var credentials = ResolveLoginCredentials(context, provider);
        var attempts = new List<Dictionary<string, object?>>();
        var failedMessage = "认证已提交，但外网仍不可用";
        foreach (var username in credentials.Usernames)
        {
            Validate(credentials); // Recheck immediately before sending a password, including suffix retries.
            CampusPortalLoginResult loginResult;
            try { loginResult = await SendLoginRequestAsync(settings, username, credentials.Password, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { loginResult = new(false, 0, "transport_error", "认证服务连接超时，请确认已接入校园网"); }
            catch (HttpRequestException)
            { loginResult = new(false, 0, "transport_error", "无法连接认证服务，请检查当前网络"); }
            Validate(credentials);
            attempts.Add(new Dictionary<string, object?>
            {
                ["username"] = MaskSecret(username), ["status_code"] = loginResult.StatusCode,
                ["accepted"] = loginResult.Accepted, ["error_kind"] = loginResult.ErrorKind, ["message"] = loginResult.Message,
            });
            if (!loginResult.Accepted)
            {
                failedMessage = loginResult.Message;
                if (loginResult.ErrorKind != "auth_rejected") break;
                continue;
            }
            // One final snapshot is the only success authority. Do not label a failed snapshot as restored.
            status = await DetectStatusAsync(context, cancellationToken).ConfigureAwait(false);
            Validate(credentials);
            if (status.CampusConnected && status.InternetConnected)
            {
                var message = "校园网心跳已补发，外网访问已恢复";
                status = WithMaintainFields(status, provider, "heartbeat", attempts, message);
                RecordNetworkAuth(context.StudentStore, provider, credentials.Account, true, status, attempts, message);
                return (message, status);
            }
            break; // An accepted account must not be logged in again using another suffix.
        }
        Validate(credentials);
        status = WithMaintainFields(status, provider, "heartbeat", attempts, failedMessage) with { OperationError = failedMessage };
        RecordNetworkAuth(context.StudentStore, provider, credentials.Account, false, status, attempts, failedMessage);
        return (failedMessage, status);
    }

    private async Task<(string Message, NetworkStatusPayload Payload)> MaintainWithExtensionAsync(
        NetworkContext context,
        NetworkSettingsDocument settings,
        string provider,
        StoredNetworkExtensionDocument extDoc,
        string revision,
        string sessionId,
        bool background,
        CancellationToken cancellationToken)
    {
        var ext = ActiveExtension!;
        void ValidateExtension()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = LoadContext(sessionId);
            if (background && _activeSession is not null && _activeSession() != sessionId
                || current.StudentStore.StudentId != context.StudentStore.StudentId
                || background && !current.Settings.Network.HeartbeatEnabled
                || ConfigurationRevision(current, background) != revision)
                throw new NetworkException(409, "网络设置已变更，本次维护已取消");
        }

        var profiles = ext.ParseProfiles(extDoc.ProfilesText);

        var snapshot = await DetectStatusAsync(context, cancellationToken).ConfigureAwait(false);
        var localIp = ResolveLocalIp(snapshot);
        if (string.IsNullOrWhiteSpace(localIp))
            throw new NetworkException(400, "未获取到本机校园网 IP，请检查网络连接");

        NetworkStatusPayload? finalStatus = null;
        var result = await ext.ConnectAsync(
            new NetworkExtensionConnectContext(
                Gateway: extDoc.Gateway,
                PortalUrl: settings.PortalUrl,
                LocalIp: localIp,
                ProfilesText: extDoc.ProfilesText,
                MacOverride: extDoc.MacOverride,
                LastOkProfile: extDoc.LastOkProfile,
                ProbeInternetAsync: async token =>
                {
                    finalStatus = await DetectStatusAsync(context, token).ConfigureAwait(false);
                    return finalStatus.CampusConnected && finalStatus.InternetConnected;
                },
                HttpSendAsync: SendHttpForExtensionAsync,
                ValidateBeforeRequest: ValidateExtension),
            cancellationToken).ConfigureAwait(false);

        ValidateExtension();
        finalStatus ??= await DetectStatusAsync(context, cancellationToken).ConfigureAwait(false);
        if (result.Connected && !string.IsNullOrWhiteSpace(result.SelectedProfile))
        {
            context.StudentStore.NetworkCredentials().SaveNetworkExtension(new StoredNetworkExtensionDocument
            {
                Enabled = true,
                ProfilesText = extDoc.ProfilesText,
                Gateway = extDoc.Gateway,
                MacOverride = extDoc.MacOverride,
                LastOkProfile = result.SelectedProfile,
                LastConnectedIp = localIp,
                LastConnectedMac = result.SelectedMac ?? string.Empty,
                UpdatedAt = DateTimeOffset.Now.ToString("O"),
            });

            var refreshed = await DetectStatusAsync(LoadContext(sessionId), cancellationToken).ConfigureAwait(false);
            refreshed = WithMaintainFields(refreshed, provider, "extension", result.Attempts, result.Message) with
            {
                ConnectedAccount = ext.MaskProfile(result.SelectedProfile),
                MacDisplay = ext.FormatMac(result.SelectedMac),
            };
            RecordNetworkAuth(context.StudentStore, provider, result.SelectedProfile, true, refreshed, result.Attempts, result.Message);
            return (result.Message, refreshed);
        }

        var failed = WithMaintainFields(finalStatus, provider, "extension", result.Attempts, result.Message) with { OperationError = result.Message };
        RecordNetworkAuth(context.StudentStore, provider, profiles.Count > 0 ? profiles[0] : "builtin", false, failed, result.Attempts, result.Message);
        return (result.Message, failed);
    }

    private NetworkConfigPayload BuildConfigPayload(NetworkContext context)
    {
        var store = context.StudentStore.NetworkCredentials();
        var credentials = BuildCredentialBundle(context.StudentStore);
        var extDoc = store.LoadNetworkExtension() ?? new StoredNetworkExtensionDocument();
        var ext = ActiveExtension;
        var available = IsExtensionAuthorized(context);
        var statusInfo = _extensionHost?.InspectForStudent(context.StudentStore.StudentId)
            ?? (available
                ? new NetworkExtensionStatusInfo("ready", string.Empty)
                : ext is not null
                    ? new NetworkExtensionStatusInfo("unauthorized", "扩展未适配当前学号")
                    : new NetworkExtensionStatusInfo("none", string.Empty));

        return new NetworkConfigPayload(
            Settings: context.Settings.Network,
            Credentials: credentials,
            CampusAccount: credentials["campus"].Account,
            StorageDir: context.StudentStore.RelativeDirectory(),
            ExtensionAvailable: available,
            ExtensionEnabled: available && extDoc.Enabled,
            ExtensionProfiles: string.Empty,
            Gateway: available ? extDoc.Gateway : string.Empty,
            MacOverride: available ? extDoc.MacOverride : string.Empty,
            LastOkProfile: available && ext is not null ? ext.MaskProfile(extDoc.LastOkProfile) : string.Empty,
            ExtensionStatus: statusInfo.Status,
            ExtensionNotice: statusInfo.Notice);
    }

    public async Task<(string Message, NetworkConfigPayload Payload)> ImportExtensionAsync(
        string sessionId,
        NetworkExtensionImportRequest request,
        CancellationToken cancellationToken = default)
    {
        var context = LoadContext(sessionId);
        if (_extensionHost is null)
            throw new NetworkException(501, "当前运行模式不支持导入扩展组件");
        if (string.IsNullOrWhiteSpace(request.FileName) || string.IsNullOrWhiteSpace(request.ContentBase64))
            throw new NetworkException(400, "请选择有效的扩展文件（.zip 或 .dll）");

        byte[] bytes;
        try { bytes = Convert.FromBase64String(request.ContentBase64); }
        catch (FormatException) { throw new NetworkException(400, "扩展文件编码无效"); }

        if (bytes.Length == 0 || bytes.Length > 16 * 1024 * 1024)
            throw new NetworkException(400, "扩展文件大小须在 16 MB 以内");

        var importResult = await _extensionHost.ImportAsync(request.FileName, bytes, cancellationToken).ConfigureAwait(false);
        if (!importResult.Ok)
            throw new NetworkException(400, string.IsNullOrWhiteSpace(importResult.Notice) ? "扩展组件导入失败" : importResult.Notice);

        var refreshed = LoadContext(sessionId);
        var payload = BuildConfigPayload(refreshed);
        var message = payload.ExtensionAvailable
            ? "扩展组件已导入并就绪"
            : string.IsNullOrWhiteSpace(payload.ExtensionNotice) ? "扩展组件已导入" : payload.ExtensionNotice;
        return (message, payload);
    }

    private async Task<(int StatusCode, string Body)> SendHttpForExtensionAsync(string url, HttpMethod method, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "CampusGI/2.0");
        using var response = await SendAsync(request, TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ((int)response.StatusCode, body);
    }

    private static string ResolveLocalIp(NetworkStatusPayload status)
    {
        var portalIp = Text(status.Portal.GetValueOrDefault("local_ip"));
        if (!string.IsNullOrWhiteSpace(portalIp)) return portalIp;
        return Text(status.Interface.GetValueOrDefault("ipv4"));
    }

    private string ConfigurationRevision(NetworkContext context, bool background)
    {
        var settings = context.Settings.Network;
        var credStore = context.StudentStore.NetworkCredentials();
        var extensionActive = IsExtensionAuthorized(context);
        return JsonSerializer.Serialize(new
        {
            settings.Provider, settings.PortalUrl, settings.ConnectivityCheckUrls,
            Enabled = background && settings.HeartbeatEnabled,
            Interval = background ? settings.HeartbeatIntervalMinutes : 0,
            ExtensionLoaded = extensionActive,
            ExtensionConfig = extensionActive ? credStore.GetNetworkExtensionRevision() : string.Empty,
            Credentials = credStore.GetRevision(settings.Provider),
        });
    }

    public static IReadOnlyList<Dictionary<string, object?>> ParseIpConfigOutput(string text)
    {
        var adapters = new List<Dictionary<string, object?>>();
        Dictionary<string, object?>? current = null;
        var currentKey = string.Empty;

        void FinalizeCurrent()
        {
            if (current is null)
            {
                return;
            }

            current["default_gateway"] = FilterStrings(current.GetValueOrDefault("default_gateway"));
            current["dns_servers"] = FilterStrings(current.GetValueOrDefault("dns_servers"));
            adapters.Add(current);
        }

        foreach (var rawLine in (text ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd();
            var stripped = line.Trim();
            var header = IpConfigHeaderPattern.Match(stripped);
            if (header.Success)
            {
                FinalizeCurrent();
                current = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = header.Groups["name"].Value.Trim(),
                    ["description"] = string.Empty,
                    ["ipv4"] = string.Empty,
                    ["subnet_mask"] = string.Empty,
                    ["default_gateway"] = new List<string>(),
                    ["dns_servers"] = new List<string>(),
                    ["mac_address"] = string.Empty,
                    ["dhcp_enabled"] = string.Empty,
                    ["dhcp_server"] = string.Empty,
                    ["media_state"] = string.Empty,
                };
                currentKey = string.Empty;
                continue;
            }

            if (current is null)
            {
                continue;
            }

            if (line.Contains(':', StringComparison.Ordinal))
            {
                var parts = line.Split(':', 2);
                var key = MapIpConfigField(parts[0]);
                var value = CleanIpConfigValue(parts[1]);
                currentKey = key;
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                if (key is "default_gateway" or "dns_servers")
                {
                    ((List<string>)current[key]!).Add(value);
                }
                else if (key is not "ipv4" and not "subnet_mask"
                    || string.IsNullOrWhiteSpace(Text(current.GetValueOrDefault(key))))
                {
                    current[key] = value;
                }
                continue;
            }

            if (currentKey is "default_gateway" or "dns_servers")
            {
                ((List<string>)current[currentKey]!).Add(CleanIpConfigValue(stripped));
            }
        }

        FinalizeCurrent();
        return adapters;
    }

    private async Task<NetworkStatusPayload> DetectStatusAsync(NetworkContext context, CancellationToken cancellationToken)
    {
        var settings = context.Settings.Network;
        var credStore = context.StudentStore.NetworkCredentials();
        var extDoc = credStore.LoadNetworkExtension() ?? new StoredNetworkExtensionDocument();
        var ext = ActiveExtension;
        var extensionAvailable = IsExtensionAuthorized(context);
        var extensionEnabled = extensionAvailable && extDoc.Enabled;
        var gatewayUri = extensionEnabled && ext is not null
            ? (ext.ResolveGatewayUri(extDoc.Gateway, settings.PortalUrl) ?? new Uri(settings.PortalUrl))
            : new Uri(settings.PortalUrl);

        var campusConnected = await PingPortalAsync(gatewayUri, cancellationToken).ConfigureAwait(false);
        var portal = campusConnected
            ? await FetchPortalSnapshotAsync(gatewayUri, cancellationToken).ConfigureAwait(false)
            : BuildEmptyPortal();
        var localIp = Text(portal.GetValueOrDefault("local_ip"));
        var networkInterface = await LoadLocalNetworkSnapshotAsync(localIp, cancellationToken).ConfigureAwait(false);
        var external = await CheckExternalConnectivityAsync(settings, gatewayUri, enableTcpFallback: extensionEnabled, cancellationToken).ConfigureAwait(false);

        var internetConnected = external.GetValueOrDefault("connected") is true;
        // Extensions can provide their own profiles without exposing them to the host.
        var hasExtensionProfiles = extensionAvailable;
        var currentIp = string.IsNullOrWhiteSpace(localIp) ? Text(networkInterface.GetValueOrDefault("ipv4")) : localIp;
        var sameConnection = campusConnected && currentIp.Length > 0 && currentIp == extDoc.LastConnectedIp;
        var connectedAccount = string.Empty;
        var macDisplay = string.Empty;
        if (extensionEnabled && ext is not null)
        {
            var portalUser = Text(portal.GetValueOrDefault("online_user"));
            connectedAccount = !string.IsNullOrWhiteSpace(portalUser)
                ? ext.MaskProfile(portalUser)
                : internetConnected && sameConnection ? ext.MaskProfile(extDoc.LastOkProfile) : string.Empty;
            macDisplay = sameConnection && !string.IsNullOrWhiteSpace(extDoc.LastConnectedMac)
                ? ext.FormatMac(extDoc.LastConnectedMac)
                : ext.CleanMac(extDoc.MacOverride) is { Length: 12 } ov
                    ? ext.FormatMac(ov)
                    : "随机生成";
        }
        var disconnectSupported = extensionEnabled && campusConnected && internetConnected && currentIp.Length > 0
            && (sameConnection && !string.IsNullOrWhiteSpace(extDoc.LastOkProfile)
                || !string.IsNullOrWhiteSpace(Text(portal.GetValueOrDefault("online_user"))));

        return new NetworkStatusPayload(
            CheckedAt: DateTimeOffset.Now.ToString("O"),
            CampusConnected: campusConnected,
            InternetConnected: internetConnected,
            NeedsHeartbeat: campusConnected && !internetConnected,
            PortalHost: gatewayUri.Host,
            Portal: portal,
            Interface: networkInterface,
            External: external,
            Settings: settings,
            Provider: NormalizeProvider(settings.Provider),
            ProviderLabel: ProviderLabel(settings.Provider),
            Action: "none",
            Attempts: [],
            Message: string.Empty,
            ExtensionAvailable: extensionAvailable,
            ExtensionEnabled: extensionEnabled,
            HasExtensionProfiles: hasExtensionProfiles,
            ConnectedAccount: connectedAccount,
            MacDisplay: macDisplay,
            DisconnectSupported: disconnectSupported);
    }

    private async Task<bool> PingPortalAsync(Uri gatewayUri, CancellationToken cancellationToken)
    {
        try
        {
            var ping = await _commandExecutor.RunAsync(
                "ping",
                ["-n", "1", "-w", "1200", gatewayUri.Host],
                TimeSpan.FromSeconds(3),
                cancellationToken).ConfigureAwait(false);
            if (ping.ExitCode == 0)
            {
                return true;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            // Fall through to HTTP probing; status detection should stay best-effort.
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, gatewayUri);
            using var response = await SendAsync(request, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return false;
        }
    }

    private async Task<Dictionary<string, object?>> FetchPortalSnapshotAsync(Uri gatewayUri, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, gatewayUri);
            using var response = await SendAsync(request, TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["local_ip"] = ExtractFirst(@"lip='([^']*)'", text),
                ["auth_ip"] = ExtractFirst(@"v4ip='([^']*)'", text),
                ["online_user"] = ExtractFirst(@"uid='([^']*)'", text),
                ["display_name"] = ExtractFirst(@"NID='([^']*)'", text),
                ["login_time"] = ExtractFirst(@"stime='([^']*)'", text),
                ["logout_time"] = ExtractFirst(@"etime='([^']*)'", text),
                ["online_seconds"] = ExtractInt(@"time='(\d+)", text),
                ["used_flow_bytes"] = ExtractInt(@"flow='(\d+)", text),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return BuildEmptyPortal();
        }
    }

    private async Task<Dictionary<string, object?>> CheckExternalConnectivityAsync(
        NetworkSettingsDocument settings,
        Uri gatewayUri,
        bool enableTcpFallback,
        CancellationToken cancellationToken)
    {
        var lastError = string.Empty;
        var reachedAnyHttp = false;
        foreach (var url in settings.ConnectivityCheckUrls)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await SendAsync(request, TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false);
                reachedAnyHttp = true;
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var target = new Uri(url);
                var finalUri = response.RequestMessage?.RequestUri ?? target;
                if (!string.Equals(finalUri.Host, target.Host, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(finalUri.Host, gatewayUri.Host, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(finalUri.Host, new Uri(settings.PortalUrl).Host, StringComparison.OrdinalIgnoreCase)
                    || text.Contains("Dr.COM", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("注销页", StringComparison.Ordinal)
                    || IsAuthenticationPage(text, target))
                {
                    lastError = "探测请求返回认证页面，未认定外网已连通";
                    continue;
                }
                // A target's own 4xx response still proves reachability; do not reauthenticate for a missing page.
                // Proxy authentication is different: it does not establish external connectivity.
                var code = (int)response.StatusCode;
                if (response.IsSuccessStatusCode || code is >= 400 and < 500 && response.StatusCode != HttpStatusCode.ProxyAuthenticationRequired)
                {
                    return new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["connected"] = true, ["checked_url"] = finalUri.ToString(),
                        ["status_code"] = code, ["detail"] = response.IsSuccessStatusCode ? "外网访问正常" : $"外网目标已响应（HTTP {code}）",
                    };
                }

                lastError = $"状态码 {(int)response.StatusCode}";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        if (enableTcpFallback && !reachedAnyHttp)
        {
            foreach (var (host, port) in TcpFallbackEndpoints)
            {
                if (await _tcpProbe(host, port, cancellationToken).ConfigureAwait(false))
                {
                    return new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["connected"] = true, ["checked_url"] = $"tcp://{host}:{port}",
                        ["status_code"] = 0, ["detail"] = "外网端口可达",
                    };
                }
            }
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["connected"] = false,
            ["checked_url"] = settings.ConnectivityCheckUrls[0],
            ["status_code"] = 0,
            ["detail"] = string.IsNullOrWhiteSpace(lastError) ? "外网访问失败" : lastError,
        };
    }

    private static async Task<bool> DefaultTcpProbeAsync(string host, int port, CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(3500));
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return false;
        }
    }

    private static bool IsAuthenticationPage(string text, Uri target)
    {
        // Inspect actual forms, not JavaScript strings containing login UI templates.
        using var document = new HtmlParser().ParseDocument(text);
        return document.QuerySelectorAll("form").Any(form =>
            form.QuerySelector("input[type=password]") is not null
            || Uri.TryCreate(target, form.GetAttribute("action"), out var action)
                && Regex.IsMatch(action.AbsolutePath, @"/(?:login|signin|sign-in|auth|sso)(?:[/?#._-]|$)", RegexOptions.IgnoreCase));
    }

    private async Task<Dictionary<string, object?>> LoadLocalNetworkSnapshotAsync(string localIp = "", CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _commandExecutor.RunAsync("ipconfig", ["/all"], TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false);
            var adapters = ParseIpConfigOutput(result.Stdout);
            var selected = adapters
                .Where(adapter => !string.IsNullOrWhiteSpace(Text(adapter.GetValueOrDefault("ipv4"))) || FilterStrings(adapter.GetValueOrDefault("default_gateway")).Count > 0)
                .DefaultIfEmpty(adapters.FirstOrDefault() ?? [])
                .MaxBy(adapter => ScoreAdapter(adapter, localIp));

            if (selected is null || selected.Count == 0)
            {
                return [];
            }

            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = Text(selected.GetValueOrDefault("name")),
                ["description"] = Text(selected.GetValueOrDefault("description")),
                ["ipv4"] = Text(selected.GetValueOrDefault("ipv4")),
                ["subnet_mask"] = Text(selected.GetValueOrDefault("subnet_mask")),
                ["default_gateway"] = FirstString(selected.GetValueOrDefault("default_gateway")),
                ["default_gateway_list"] = FilterStrings(selected.GetValueOrDefault("default_gateway")),
                ["dns_servers"] = FilterStrings(selected.GetValueOrDefault("dns_servers")),
                ["mac_address"] = Text(selected.GetValueOrDefault("mac_address")),
                ["dhcp_enabled"] = Text(selected.GetValueOrDefault("dhcp_enabled")),
                ["dhcp_server"] = Text(selected.GetValueOrDefault("dhcp_server")),
                ["media_state"] = Text(selected.GetValueOrDefault("media_state")),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return [];
        }
    }

    private async Task<CampusPortalLoginResult> SendLoginRequestAsync(NetworkSettingsDocument settings, string username, string password, CancellationToken cancellationToken)
    {
        var callback = $"dr{Random.Shared.Next(1000, 9999)}";
        var query = new Dictionary<string, string>
        {
            ["callback"] = callback,
            ["DDDDD"] = username,
            ["upass"] = password,
            ["0MKKey"] = "123456",
            ["R1"] = "0",
            ["R2"] = string.Empty,
            ["R3"] = "0",
            ["R6"] = "0",
            ["para"] = "00",
            ["v6ip"] = string.Empty,
            ["terminal_type"] = "1",
            ["lang"] = "zh-cn",
            ["jsVersion"] = "4.2",
            ["v"] = Random.Shared.Next(1000, 9999).ToString(),
        };
        var url = $"{new Uri(new Uri(settings.PortalUrl), "drcom/login")}?{string.Join("&", query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"))}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await SendAsync(request, TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return CampusPortalLoginResult.Parse(text, (int)response.StatusCode, username, password);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        return await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
    }

    private NetworkContext LoadContext(string sessionId)
    {
        var cleaned = (sessionId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            throw new AuthException(401, "会话不能为空");
        }

        var session = _dataRoot.Sessions().Load(cleaned)
            ?? throw new AuthException(401, "会话不存在或已过期，请重新登录");
        var studentId = string.IsNullOrWhiteSpace(session.StudentId) ? session.User : session.StudentId;
        var studentStore = _dataRoot.ForStudent(studentId);
        var settings = AuthSettingsCatalog.Normalize(studentStore.LoadPreferences() ?? AuthSettingsCatalog.CreateDefault());
        return new NetworkContext(session, studentStore, settings);
    }

    private static Dictionary<string, NetworkProviderCredential> BuildCredentialBundle(XkeStudentStore studentStore)
    {
        var result = new Dictionary<string, NetworkProviderCredential>(StringComparer.Ordinal);
        foreach (var provider in ProviderKeys)
        {
            var stored = studentStore.NetworkCredentials().Load(provider);
            result[provider] = new NetworkProviderCredential(
                Account: stored?.Account ?? string.Empty,
                Password: MaskSecret(stored?.Password ?? string.Empty));
        }

        return result;
    }

    private static void SaveProviderCredential(XkeStudentStore studentStore, string provider, string account, string password)
    {
        var current = studentStore.NetworkCredentials().Load(provider);
        var normalizedAccount = string.IsNullOrWhiteSpace(account) ? current?.Account ?? string.Empty : account.Trim();
        var rawPassword = password ?? string.Empty;
        var unchangedPassword = rawPassword.Length == 0 || rawPassword == MaskSecret(current?.Password ?? string.Empty);
        var normalizedPassword = unchangedPassword
            ? normalizedAccount == current?.Account ? current.Password : string.Empty
            : rawPassword;
        if (string.IsNullOrWhiteSpace(normalizedAccount) && string.IsNullOrWhiteSpace(normalizedPassword) && current is null)
        {
            return;
        }

        // Network passwords are independent from teaching-system credentials and DPAPI protected.
        studentStore.NetworkCredentials().Save(new StoredNetworkCredentialDocument
        {
            Provider = provider,
            Account = normalizedAccount,
            Password = normalizedPassword,
            UpdatedAt = DateTimeOffset.Now.ToString("O"),
        });
    }

    private NetworkLoginCredentials ResolveLoginCredentials(NetworkContext context, string provider)
    {
        var stored = context.StudentStore.NetworkCredentials().Load(provider);
        if (stored is null || string.IsNullOrWhiteSpace(stored.Account) || string.IsNullOrWhiteSpace(stored.Password))
        {
            throw new NetworkException(400, "请先在连接设置中配置账号或密码");
        }

        if (provider == "campus" || stored.Account.Contains('@', StringComparison.Ordinal))
        {
            return new NetworkLoginCredentials(stored.Account, stored.Password, [stored.Account]);
        }

        var usernames = ProviderSuffixes(provider)
            .Select(suffix => $"{stored.Account}{suffix}")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return new NetworkLoginCredentials(stored.Account, stored.Password, usernames.Length == 0 ? [stored.Account] : usernames);
    }

    private void RecordNetworkAuth(
        XkeStudentStore studentStore,
        string provider,
        string account,
        bool success,
        NetworkStatusPayload status,
        IReadOnlyList<Dictionary<string, object?>> attempts,
        string message)
    {
        var history = studentStore.LoadNetworkAuthHistory();
        var records = history.Records.ToList();
        records.Add(new NetworkAuthRecordDocument
        {
            RecordedAt = DateTimeOffset.Now.ToString("O"),
            Provider = provider,
            ProviderLabel = ProviderLabel(provider),
            Account = MaskSecret(account),
            Success = success,
            Message = message,
            Attempts = attempts,
            Status = StatusToDictionary(status),
        });
        if (records.Count > 200)
        {
            records = records.Skip(records.Count - 200).ToList();
        }

        studentStore.SaveNetworkAuthHistory(new NetworkAuthHistoryDocument { Records = records });
    }

    private static Dictionary<string, object?> StatusToDictionary(NetworkStatusPayload status)
    {
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["checked_at"] = status.CheckedAt,
            ["campus_connected"] = status.CampusConnected,
            ["internet_connected"] = status.InternetConnected,
            ["needs_heartbeat"] = status.NeedsHeartbeat,
            ["portal_host"] = status.PortalHost,
            ["portal"] = status.Portal,
            ["interface"] = status.Interface,
            ["external"] = status.External,
            ["provider"] = status.Provider,
            ["provider_label"] = status.ProviderLabel,
            ["action"] = status.Action,
            ["attempts"] = status.Attempts,
            ["message"] = status.Message,
            ["operation_error"] = status.OperationError,
        };
    }

    private static NetworkStatusPayload WithMaintainFields(
        NetworkStatusPayload status,
        string provider,
        string action,
        IReadOnlyList<Dictionary<string, object?>> attempts,
        string message)
    {
        return status with
        {
            Provider = provider,
            ProviderLabel = ProviderLabel(provider),
            Action = action,
            Attempts = attempts,
            Message = message,
        };
    }

    private static string NormalizeProvider(string provider)
    {
        var cleaned = (provider ?? string.Empty).Trim().ToLowerInvariant();
        return AppOptions.NetworkProviders.Contains(cleaned, StringComparer.Ordinal) ? cleaned : "campus";
    }

    private static string ProviderLabel(string provider)
    {
        return NormalizeProvider(provider) switch
        {
            "telecom" => "中国电信",
            "unicom" => "中国联通",
            "mobile" => "中国移动",
            _ => "校园网",
        };
    }

    private static IReadOnlyList<string> ProviderSuffixes(string provider)
    {
        return NormalizeProvider(provider) switch
        {
            "telecom" => ["@telecom", "@dx"],
            "unicom" => ["@unicom", "@lt"],
            "mobile" => ["@cmcc"],
            _ => [string.Empty],
        };
    }

    private static Dictionary<string, object?> BuildEmptyPortal()
    {
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["local_ip"] = string.Empty,
            ["auth_ip"] = string.Empty,
            ["online_user"] = string.Empty,
            ["display_name"] = string.Empty,
            ["login_time"] = string.Empty,
            ["logout_time"] = string.Empty,
            ["online_seconds"] = null,
            ["used_flow_bytes"] = null,
        };
    }

    private static string MapIpConfigField(string label)
    {
        var normalized = Regex.Replace(label ?? string.Empty, @"[\s\.\u3000]+", string.Empty).ToLowerInvariant();
        if (normalized.Contains("description", StringComparison.Ordinal) || normalized.Contains("描述", StringComparison.Ordinal)) return "description";
        if (normalized.Contains("ipv4address", StringComparison.Ordinal) || normalized.Contains("ipv4地址", StringComparison.Ordinal)) return "ipv4";
        if (normalized.Contains("subnetmask", StringComparison.Ordinal) || normalized.Contains("子网掩码", StringComparison.Ordinal)) return "subnet_mask";
        if (normalized.Contains("defaultgateway", StringComparison.Ordinal) || normalized.Contains("默认网关", StringComparison.Ordinal)) return "default_gateway";
        if (normalized.Contains("dnsservers", StringComparison.Ordinal) || normalized.Contains("dns服务器", StringComparison.Ordinal)) return "dns_servers";
        if (normalized.Contains("physicaladdress", StringComparison.Ordinal) || normalized.Contains("物理地址", StringComparison.Ordinal)) return "mac_address";
        if (normalized.Contains("dhcpenabled", StringComparison.Ordinal) || normalized.Contains("dhcp已启用", StringComparison.Ordinal)) return "dhcp_enabled";
        if (normalized.Contains("dhcpserver", StringComparison.Ordinal) || normalized.Contains("dhcp服务器", StringComparison.Ordinal)) return "dhcp_server";
        if (normalized.Contains("mediastate", StringComparison.Ordinal) || normalized.Contains("媒体状态", StringComparison.Ordinal)) return "media_state";
        return string.Empty;
    }

    private static string CleanIpConfigValue(string value)
    {
        return Regex.Replace((value ?? string.Empty).Trim(), @"\((?:Preferred|首选)\)\s*$", string.Empty, RegexOptions.IgnoreCase).Trim();
    }

    private static int ScoreAdapter(Dictionary<string, object?> adapter, string localIp)
    {
        var score = 0;
        var nameBlob = $"{Text(adapter.GetValueOrDefault("name"))} {Text(adapter.GetValueOrDefault("description"))}".ToLowerInvariant();
        var mediaState = Text(adapter.GetValueOrDefault("media_state")).ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(localIp) && Text(adapter.GetValueOrDefault("ipv4")) == localIp) score += 200;
        if (FilterStrings(adapter.GetValueOrDefault("default_gateway")).Count > 0) score += 40;
        if (FilterStrings(adapter.GetValueOrDefault("dns_servers")).Count > 0) score += 18;
        if (!string.IsNullOrWhiteSpace(Text(adapter.GetValueOrDefault("ipv4")))) score += 20;
        if (mediaState.Contains("disconnected", StringComparison.Ordinal) || mediaState.Contains("断开", StringComparison.Ordinal)) score -= 120;
        foreach (var token in new[] { "vmware", "hyper-v", "wsl", "virtual", "tunnel", "mihomo", "loopback", "vethernet" })
        {
            if (nameBlob.Contains(token, StringComparison.Ordinal)) score -= 40;
        }

        if (nameBlob.Contains("ethernet", StringComparison.Ordinal) || nameBlob.Contains("以太网", StringComparison.Ordinal)) score += 10;
        if (nameBlob.Contains("wlan", StringComparison.Ordinal) || nameBlob.Contains("wi-fi", StringComparison.Ordinal) || nameBlob.Contains("wireless", StringComparison.Ordinal) || nameBlob.Contains("无线", StringComparison.Ordinal)) score += 8;
        return score;
    }

    private static List<string> FilterStrings(object? value)
    {
        if (value is IEnumerable<string> values)
        {
            return values.Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item.Trim()).ToList();
        }

        if (value is IEnumerable<object?> objects)
        {
            return objects.Select(Text).Where(item => !string.IsNullOrWhiteSpace(item)).ToList();
        }

        var text = Text(value);
        return string.IsNullOrWhiteSpace(text) ? [] : [text];
    }

    private static string FirstString(object? value)
    {
        return FilterStrings(value).FirstOrDefault() ?? string.Empty;
    }

    private static string Text(object? value)
    {
        return value switch
        {
            null => string.Empty,
            JsonElement element when element.ValueKind == JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonElement element => element.ToString(),
            _ => value.ToString() ?? string.Empty,
        };
    }

    private static string MaskSecret(string value)
    {
        var text = (value ?? string.Empty).Trim();
        return text.Length switch
        {
            0 => string.Empty,
            <= 2 => new string('*', text.Length),
            <= 6 => $"{text[..1]}{new string('*', text.Length - 2)}{text[^1..]}",
            _ => $"{text[..2]}{new string('*', text.Length - 4)}{text[^2..]}",
        };
    }

    private static string ExtractFirst(string pattern, string text)
    {
        var match = Regex.Match(text ?? string.Empty, pattern, RegexOptions.Singleline);
        return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
    }

    private static int? ExtractInt(string pattern, string text)
    {
        return int.TryParse(ExtractFirst(pattern, text), out var value) ? value : null;
    }

    private sealed record NetworkContext(
        StoredSessionDocument Session,
        XkeStudentStore StudentStore,
        AppSettingsDocument Settings);

    private sealed record NetworkLoginCredentials(string Account, string Password, IReadOnlyList<string> Usernames);
}
