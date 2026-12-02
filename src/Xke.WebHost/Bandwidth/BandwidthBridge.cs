using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Xke.Core.Auth;
using Xke.Core.Network;

namespace Xke.WebHost.Bandwidth;

public sealed class BandwidthBridge : BackgroundService
{
    private readonly AuthService _auth;
    private readonly NetworkService _network;
    private readonly IBandwidthComponentClient? _client;
    private readonly object _sessionLock = new();
    private string? _ownerSessionId;
    private bool _running;

    public BandwidthBridge(AuthService auth, NetworkService network, IBandwidthComponentClient? client = null)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _network = network ?? throw new ArgumentNullException(nameof(network));
        _client = client;
    }

    public bool IsSupported => _client is not null;

    public async Task<JsonElement> GetStateAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        RequireAuthorizedSession(sessionId);
        var client = RequireClient();
        var state = await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        TrackRunning(sessionId, state);
        return state;
    }

    public async Task<JsonElement> GetConfigAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        RequireAuthorizedSession(sessionId);
        return await RequireClient().GetConfigAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<JsonElement> SaveConfigAsync(string sessionId, JsonElement config, CancellationToken cancellationToken = default)
    {
        RequireAuthorizedSession(sessionId);
        return await RequireClient().SaveConfigAsync(config, cancellationToken).ConfigureAwait(false);
    }

    public async Task<JsonElement> CheckAsync(string sessionId, string? interfaceName, string[]? ips, CancellationToken cancellationToken = default)
    {
        RequireAuthorizedSession(sessionId);
        return await RequireClient().CheckAsync(interfaceName, ips, cancellationToken).ConfigureAwait(false);
    }

    public async Task<JsonElement> StartAsync(string sessionId, bool replaceExistingProxy, CancellationToken cancellationToken = default)
    {
        RequireAuthorizedSession(sessionId);
        var client = RequireClient();

        // Confirm campus network connectivity before starting multi-source forwarding.
        var (_, networkStatus) = await _network.GetStatusAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (!networkStatus.CampusConnected || !networkStatus.InternetConnected)
        {
            throw new NetworkException(409, "校园网尚未连通外网，请先完成校园网连接");
        }

        if (!string.Equals(_auth.ActiveSessionId, sessionId, StringComparison.Ordinal))
        {
            throw new NetworkException(409, "当前会话已切换，已取消开启带宽聚合");
        }

        var state = await client.StartAsync(replaceExistingProxy, cancellationToken).ConfigureAwait(false);
        TrackRunning(sessionId, state);
        return state;
    }

    public async Task<JsonElement> StopAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        RequireAuthorizedSession(sessionId);
        var client = RequireClient();
        var state = await client.StopAsync(cancellationToken).ConfigureAwait(false);
        TrackRunning(null, state);
        return state;
    }

    public async Task<JsonElement> SetSystemProxyAsync(string sessionId, bool enabled, bool replaceExistingProxy, CancellationToken cancellationToken = default)
    {
        RequireAuthorizedSession(sessionId);
        var client = RequireClient();
        var state = await client.SetSystemProxyAsync(enabled, replaceExistingProxy, cancellationToken).ConfigureAwait(false);
        TrackRunning(sessionId, state);
        return state;
    }

    public Task<JsonElement> ApplyAddressesAsync(string sessionId, string interfaceName, string[] ips, CancellationToken cancellationToken = default)
    {
        RequireAuthorizedSession(sessionId);
        if (string.IsNullOrWhiteSpace(interfaceName))
        {
            throw new NetworkException(400, "请先选择物理网卡");
        }

        if (ips.Length == 0)
        {
            throw new NetworkException(400, "请先填写需要挂载的源 IP");
        }

        return RequireClient().ApplyAddressesAsync(interfaceName.Trim(), ips, cancellationToken);
    }

    public Task<JsonElement> CleanAddressesAsync(string sessionId, string interfaceName, CancellationToken cancellationToken = default)
    {
        RequireAuthorizedSession(sessionId);
        if (string.IsNullOrWhiteSpace(interfaceName))
        {
            throw new NetworkException(400, "请先选择物理网卡");
        }

        return RequireClient().CleanAddressesAsync(interfaceName.Trim(), cancellationToken);
    }

    public async Task StopSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (_client is null)
        {
            return;
        }

        bool shouldStop;
        lock (_sessionLock)
        {
            shouldStop = _running && string.Equals(_ownerSessionId, sessionId, StringComparison.Ordinal);
            if (shouldStop)
            {
                _ownerSessionId = null;
                _running = false;
            }
        }

        if (!shouldStop)
        {
            return;
        }

        try
        {
            await _client.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Keep logout resilient even if the child host is already stopping.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_client is null)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            string? owner;
            bool running;
            lock (_sessionLock)
            {
                owner = _ownerSessionId;
                running = _running;
            }

            if (!running || string.IsNullOrEmpty(owner))
            {
                continue;
            }

            var active = _auth.ActiveSessionId;
            var observation = _network.LastConnectionObservation;
            var disconnected = observation is { } obs
                && string.Equals(obs.Session, owner, StringComparison.Ordinal)
                && !obs.Connected;
            if (!string.Equals(active, owner, StringComparison.Ordinal) || disconnected)
            {
                await StopSessionAsync(owner, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void RequireAuthorizedSession(string sessionId)
    {
        _network.GetConfig(sessionId);
        if (!string.Equals(_auth.ActiveSessionId, sessionId, StringComparison.Ordinal))
        {
            throw new NetworkException(409, "请使用当前活动账号会话操作带宽聚合");
        }
    }

    private IBandwidthComponentClient RequireClient()
        => _client ?? throw new NetworkException(501, "带宽聚合组件暂未就绪");

    private void TrackRunning(string? sessionId, JsonElement state)
    {
        var isRunning = state.ValueKind == JsonValueKind.Object
            && state.TryGetProperty("running", out var runningProp)
            && runningProp.ValueKind == JsonValueKind.True;
        lock (_sessionLock)
        {
            _running = isRunning;
            _ownerSessionId = isRunning ? sessionId : null;
        }
    }
}
