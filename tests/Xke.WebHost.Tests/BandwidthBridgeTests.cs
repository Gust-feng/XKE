using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xke.Contracts.Requests;
using Xke.Core.Network;
using Xke.WebHost.Bandwidth;
using Xunit;

namespace Xke.WebHost.Tests;

public sealed class BandwidthBridgeTests
{
    [Fact]
    public async Task AggregationEndpoints_RequireDesktopCapabilityAndReturn501WhenComponentAbsent()
    {
        using var webRoot = new TemporaryWebRoot();
        using var dataRoot = new TemporaryDirectory("xke-bw-absent");

        await using var browserHost = await WebHostTestServer.StartAsync(
            webRoot,
            dataRoot,
            hostMode: "standalone",
            jwScheduleClient: new DefaultFakeJwScheduleClient());
        var sid1 = await LoginAsync(browserHost.Client, "20260001");
        using var forbidden = await browserHost.Client.GetAsync($"/api/network/aggregation?session_id={sid1}");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        await using var desktopHost = await WebHostTestServer.StartAsync(
            webRoot,
            dataRoot,
            hostMode: "desktop-webview",
            jwScheduleClient: new DefaultFakeJwScheduleClient());
        var sid2 = await LoginAsync(desktopHost.Client, "20260001");
        using var unsupported = await desktopHost.Client.GetAsync($"/api/network/aggregation?session_id={sid2}");
        Assert.Equal(HttpStatusCode.NotImplemented, unsupported.StatusCode);
    }

    [Fact]
    public async Task AggregationBridge_VerifiesNetworkBeforeStartAndStopsOnLogout()
    {
        using var webRoot = new TemporaryWebRoot();
        using var dataRoot = new TemporaryDirectory("xke-bw-bridge");
        var fakeClient = new FakeBandwidthClient();
        var handler = new FakeAggregationNetHandler { InternetOnline = false };
        var executor = new FakeAggregationExecutor();

        var service = new XkeWebHostService(new XkeWebHostOptions
        {
            HostMode = "desktop-webview",
            DesktopRequestToken = "synthetic-desktop-capability",
            RuntimeChannel = "dotnet8-test",
            WebRootPath = webRoot.RootPath,
            EnableBackgroundTasks = false,
            ScheduleApiOptions = new Xke.Core.Schedule.ScheduleApiOptions(),
            AuthDataRootPath = dataRoot.RootPath,
            JwScheduleClient = new DefaultFakeJwScheduleClient(),
            JwLoginProtocolFactory = (user, password) => new Xke.Core.Auth.Jw.DirectJwLoginProtocol(user, password, new HttpClient(new ProtocolHandler())),
            NetworkHttpMessageHandler = handler,
            NetworkCommandExecutor = executor,
            BandwidthClient = fakeClient,
            Urls = ["http://127.0.0.1:0"],
        });

        await using var host = new StartedWebHost(service, await service.StartAsync());
        var sid = await LoginAsync(host.Client, "20260001");

        // Reject start while campus internet is offline.
        using var offlineStart = await host.Client.PostAsJsonAsync($"/api/network/aggregation/start?session_id={sid}", new { });
        Assert.Equal(HttpStatusCode.Conflict, offlineStart.StatusCode);
        Assert.False(fakeClient.Started);

        // Online -> start succeeds.
        handler.InternetOnline = true;
        using var onlineStart = await host.Client.PostAsJsonAsync($"/api/network/aggregation/start?session_id={sid}", new { });
        Assert.Equal(HttpStatusCode.OK, onlineStart.StatusCode);
        Assert.True(fakeClient.Started);

        // Authorized address apply and clean forward to the pinned component client.
        using var apply = await host.Client.PostAsJsonAsync($"/api/network/aggregation/ips/apply?session_id={sid}", new { interface_name = "WLAN", ips = new[] { "10.10.0.10" } });
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);
        Assert.Equal(["10.10.0.10"], fakeClient.AppliedIps);

        using var clean = await host.Client.PostAsJsonAsync($"/api/network/aggregation/ips/clean?session_id={sid}", new { interface_name = "WLAN" });
        Assert.Equal(HttpStatusCode.OK, clean.StatusCode);
        Assert.Equal("WLAN", fakeClient.CleanedInterface);

        // Logging out stops active aggregation session cleanly.
        using var logout = await host.Client.PostAsync($"/api/auth/logout?session_id={sid}", null);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.False(fakeClient.Started);
    }

    private static async Task<string> LoginAsync(HttpClient client, string studentId)
    {
        var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            user = studentId,
            password = "synthetic-password",
            prelogin_mode = "capture",
        });
        using var doc = await WebHostTestJson.ReadJsonAsync(login);
        var data = WebHostTestJson.GetData(doc);
        if (data.TryGetProperty("session_id", out var sessionProp) && sessionProp.ValueKind == JsonValueKind.String)
        {
            return sessionProp.GetString()!;
        }

        var challengeId = data.GetProperty("challenge_id").GetString()!;
        var submit = await client.PostAsJsonAsync("/api/auth/captcha", new
        {
            challenge_id = challengeId,
            captcha_code = "1234",
        });
        using var submitDoc = await WebHostTestJson.ReadJsonAsync(submit);
        return WebHostTestJson.GetData(submitDoc).GetProperty("session_id").GetString()!;
    }

    private sealed class FakeBandwidthClient : IBandwidthComponentClient
    {
        public bool Started { get; private set; }
        public string[] AppliedIps { get; private set; } = [];
        public string CleanedInterface { get; private set; } = string.Empty;

        public Task<JsonElement> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Json("""{"supported":true,"state":"stopped","running":false,"interface_name":"WLAN","fallback_ip":"","socks5_listen":"127.0.0.1:17890","http_listen":"127.0.0.1:17891","strategy":"round-robin","system_proxy_enabled":false,"elevated":false,"uptime_seconds":0,"total_conns":0,"active_conns":0,"bytes_down":0,"bytes_up":0,"down_bytes_per_sec":0,"up_bytes_per_sec":0,"healthy_ips":2,"configured_ips":2,"missing_ips":[],"per_ip":[],"message":""}"""));

        public Task<JsonElement> GetConfigAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Json("""{"config":{},"interfaces":[],"managed_ips":[],"protected_ips":[],"elevated":false}"""));

        public Task<JsonElement> SaveConfigAsync(JsonElement config, CancellationToken cancellationToken = default)
            => GetConfigAsync(cancellationToken);

        public Task<JsonElement> CheckAsync(string? interfaceName, string[]? ips, CancellationToken cancellationToken = default)
            => Task.FromResult(Json("""{"ok":true,"interface_name":"WLAN","gateway":"10.10.0.1","gateway_ok":false,"gateway_rtt_ms":null,"gateway_error":"","target":"https://example.test/","items":[],"message":"ok"}"""));

        public Task<JsonElement> StartAsync(bool replaceExistingProxy, CancellationToken cancellationToken = default)
        {
            Started = true;
            return Task.FromResult(Json("""{"supported":true,"state":"running","running":true,"interface_name":"WLAN","fallback_ip":"","socks5_listen":"127.0.0.1:17890","http_listen":"127.0.0.1:17891","strategy":"round-robin","system_proxy_enabled":false,"elevated":false,"uptime_seconds":1,"total_conns":0,"active_conns":0,"bytes_down":0,"bytes_up":0,"down_bytes_per_sec":0,"up_bytes_per_sec":0,"healthy_ips":2,"configured_ips":2,"missing_ips":[],"per_ip":[],"message":""}"""));
        }

        public Task<JsonElement> StopAsync(CancellationToken cancellationToken = default)
        {
            Started = false;
            return GetStatusAsync(cancellationToken);
        }

        public Task<JsonElement> SetSystemProxyAsync(bool enabled, bool replaceExistingProxy, CancellationToken cancellationToken = default)
            => GetStatusAsync(cancellationToken);

        public Task<JsonElement> ApplyAddressesAsync(string interfaceName, string[] ips, CancellationToken cancellationToken = default)
        {
            AppliedIps = ips;
            return Task.FromResult(Json("""{"ok":true,"elevating":false,"interface_name":"WLAN","added":["10.10.0.10"],"existed":[],"removed":[],"missing":[],"message":"源 IP 已添加到网卡"}"""));
        }

        public Task<JsonElement> CleanAddressesAsync(string interfaceName, CancellationToken cancellationToken = default)
        {
            CleanedInterface = interfaceName;
            return Task.FromResult(Json("""{"ok":true,"elevating":false,"interface_name":"WLAN","added":[],"existed":[],"removed":[],"missing":[],"message":"已清理附加源 IP"}"""));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static JsonElement Json(string raw)
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.Clone();
        }
    }

    private sealed class FakeAggregationExecutor : INetworkCommandExecutor
    {
        public Task<NetworkCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
            => Task.FromResult(new NetworkCommandResult(0, string.Equals(fileName, "ipconfig", StringComparison.OrdinalIgnoreCase)
                ? "Wireless LAN adapter WLAN:\r\n   IPv4 Address. . . . . . . . . . . : 10.10.0.8\r\n" : "ok", string.Empty));
    }

    private sealed class FakeAggregationNetHandler : HttpMessageHandler
    {
        public bool InternetOnline { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = InternetOnline || request.RequestUri!.Host == "10.199.199.199"
                ? "<html><body>ok</body></html>"
                : "<html><body>Dr.COM 注销页</body></html>";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(body),
            });
        }
    }
}
