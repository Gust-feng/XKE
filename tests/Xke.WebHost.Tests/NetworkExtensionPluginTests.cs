using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xke.Contracts.Models;
using Xke.Contracts.Network;
using Xke.Contracts.Requests;
using Xke.Core.Network;
using Xunit;

namespace Xke.WebHost.Tests;

public sealed class NetworkExtensionPluginTests
{
    [Fact]
    public async Task AbsentPlugin_UsesStandardDrcomAndReturns501OnDisconnect()
    {
        using var webRoot = new TemporaryWebRoot();
        using var dataRoot = new TemporaryDirectory("xke-no-ext");
        var handler = new FakeExtensionNetworkHandler();
        var executor = new FakeExtensionCommandExecutor();

        await using var host = await WebHostTestServer.StartAsync(
            webRoot,
            dataRoot,
            jwScheduleClient: new DefaultFakeJwScheduleClient(),
            networkHttpMessageHandler: handler,
            networkCommandExecutor: executor,
            networkExtension: null);

        var sid = await LoginAsync(host.Client, "20260001");

        using var configResp = await host.Client.GetAsync($"/api/network/config?session_id={sid}");
        using var configDoc = await WebHostTestJson.ReadJsonAsync(configResp);
        var configData = WebHostTestJson.GetData(configDoc);
        Assert.Equal(HttpStatusCode.OK, configResp.StatusCode);
        Assert.False(configData.TryGetProperty("extension_available", out var av) && av.GetBoolean());

        using var disconnectResp = await host.Client.PostAsync($"/api/network/disconnect?session_id={sid}", content: null);
        Assert.Equal(HttpStatusCode.NotImplemented, disconnectResp.StatusCode);
    }

    [Fact]
    public async Task LoadedPlugin_UsesBuiltInAccounts_AutoEnabled_AndDisconnects()
    {
        using var webRoot = new TemporaryWebRoot();
        using var dataRoot = new TemporaryDirectory("xke-with-ext");
        var handler = new FakeExtensionNetworkHandler();
        var executor = new FakeExtensionCommandExecutor();
        var extension = new TestContractNetworkExtension(builtInAccountCount: 2);

        await using var host = await WebHostTestServer.StartAsync(
            webRoot,
            dataRoot,
            jwScheduleClient: new DefaultFakeJwScheduleClient(),
            networkHttpMessageHandler: handler,
            networkCommandExecutor: executor,
            networkExtension: extension);

        var sid = await LoginAsync(host.Client, "20260001");

        using var initialConfigResp = await host.Client.GetAsync($"/api/network/config?session_id={sid}");
        using var initialConfigDoc = await WebHostTestJson.ReadJsonAsync(initialConfigResp);
        var initialConfig = WebHostTestJson.GetData(initialConfigDoc);
        Assert.True(initialConfig.GetProperty("extension_available").GetBoolean());
        Assert.False(initialConfig.GetProperty("extension_enabled").GetBoolean());
        Assert.Equal(string.Empty, initialConfig.GetProperty("extension_profiles").GetString());

        foreach (var invalid in new NetworkConfigRequest[]
        {
            new() { Gateway = "http://bad gateway/", HeartbeatIntervalMinutes = 13, CampusAccount = "synthetic", CampusPassword = "test" },
            new() { MacOverride = "bad", HeartbeatIntervalMinutes = 13, CampusAccount = "synthetic", CampusPassword = "test" },
            new() { PortalUrl = "", HeartbeatIntervalMinutes = 13, CampusAccount = "synthetic", CampusPassword = "test" },
            new() { ConnectivityCheckUrls = [], HeartbeatIntervalMinutes = 13 },
            new() { ConnectivityCheckUrls = ["https://example.test", "file:///invalid"], HeartbeatIntervalMinutes = 13 },
        })
        {
            using var rejected = await host.Client.PostAsJsonAsync($"/api/network/config?session_id={sid}", invalid);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            var student = new Xke.Storage.XkeDataRoot(dataRoot.RootPath).ForStudent("20260001");
            Assert.Equal(5, student.LoadPreferences()!.Network.HeartbeatIntervalMinutes);
            Assert.Null(student.NetworkCredentials().Load("campus"));
        }

        // Enable extension and configure gateway; accounts come from the built-in pool (no manual entry).
        using var saveResp = await host.Client.PostAsJsonAsync(
            $"/api/network/config?session_id={sid}",
            new NetworkConfigRequest { ExtensionEnabled = true, Gateway = "http://10.1.99.100:801/portal" });
        Assert.Equal(HttpStatusCode.OK, saveResp.StatusCode);

        // Built-in accounts require no manual entry: a force maintain connects directly, no plaintext回显.
        using var connectResp = await host.Client.PostAsJsonAsync(
            $"/api/network/maintain?session_id={sid}",
            new NetworkActionRequest { Force = true });
        using var connectDoc = await WebHostTestJson.ReadJsonAsync(connectResp);
        var connectData = WebHostTestJson.GetData(connectDoc);

        Assert.Equal(HttpStatusCode.OK, connectResp.StatusCode);
        Assert.True(connectData.GetProperty("internet_connected").GetBoolean());
        Assert.Equal(["18000000001", "18000000002"], handler.LoginAccounts);
        Assert.Contains("18000000001", handler.LogoutAccounts);
        Assert.All(handler.Macs, mac => Assert.StartsWith("02", mac, StringComparison.OrdinalIgnoreCase));

        using var statusResp = await host.Client.GetAsync($"/api/network/status?session_id={sid}");
        using var statusDoc = await WebHostTestJson.ReadJsonAsync(statusResp);
        var statusData = WebHostTestJson.GetData(statusDoc);
        Assert.True(statusData.GetProperty("internet_connected").GetBoolean());
        Assert.True(statusData.GetProperty("extension_available").GetBoolean());
        Assert.True(statusData.GetProperty("has_extension_profiles").GetBoolean());
        Assert.True(statusData.GetProperty("disconnect_supported").GetBoolean());
        Assert.Equal("***0002", statusData.GetProperty("connected_account").GetString());
        Assert.False(string.IsNullOrWhiteSpace(statusData.GetProperty("mac_display").GetString()));

        using var disconnectResp = await host.Client.PostAsync($"/api/network/disconnect?session_id={sid}", content: null);
        using var disconnectDoc = await WebHostTestJson.ReadJsonAsync(disconnectResp);
        var disconnectData = WebHostTestJson.GetData(disconnectDoc);
        Assert.Equal(HttpStatusCode.OK, disconnectResp.StatusCode);
        Assert.False(disconnectData.GetProperty("internet_connected").GetBoolean());
        Assert.Contains("18000000002", handler.LogoutAccounts);
    }

    [Fact]
    public async Task LoadedPlugin_WhenStudentIsUnauthorized_FallsBackPassivelyToStandardMode()
    {
        using var webRoot = new TemporaryWebRoot();
        using var dataRoot = new TemporaryDirectory("xke-unauthorized-ext");
        var handler = new FakeExtensionNetworkHandler();
        var executor = new FakeExtensionCommandExecutor();
        var extension = new TestContractNetworkExtension(authorizedStudentId: "20269999");

        await using var host = await WebHostTestServer.StartAsync(
            webRoot,
            dataRoot,
            jwScheduleClient: new DefaultFakeJwScheduleClient(),
            networkHttpMessageHandler: handler,
            networkCommandExecutor: executor,
            networkExtension: extension);

        var sid = await LoginAsync(host.Client, "20260001");

        using var configResp = await host.Client.GetAsync($"/api/network/config?session_id={sid}");
        using var configDoc = await WebHostTestJson.ReadJsonAsync(configResp);
        var configData = WebHostTestJson.GetData(configDoc);
        Assert.Equal(HttpStatusCode.OK, configResp.StatusCode);
        Assert.False(configData.TryGetProperty("extension_available", out var av) && av.GetBoolean());

        using var disconnectResp = await host.Client.PostAsync($"/api/network/disconnect?session_id={sid}", content: null);
        Assert.Equal(HttpStatusCode.NotImplemented, disconnectResp.StatusCode);
    }

    private sealed class TestContractNetworkExtension(string? authorizedStudentId = null, int builtInAccountCount = 0) : INetworkExtension
    {
        private readonly string[] _builtIn = builtInAccountCount >= 2 ? ["18000000001", "18000000002"] : builtInAccountCount == 1 ? ["18000000001"] : [];
        public string Id => "xke.net-extension.test";

        public bool IsAuthorized(string studentId)
            => authorizedStudentId is null
               || string.Equals(authorizedStudentId, studentId, StringComparison.Ordinal);

        public IReadOnlyList<string> ParseProfiles(string? raw)
            => string.IsNullOrWhiteSpace(raw)
                ? []
                : raw.Split(['\n', '\r', ' ', '\t', ',', '，', ';', '；', '|'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(item => item.Trim())
                    .Where(item => item.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

        public string CleanMac(string? raw)
        {
            var hex = new string((raw ?? string.Empty).ToLowerInvariant().Where(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')).ToArray());
            return hex.Length == 12 ? hex : string.Empty;
        }

        public string FormatMac(string? hex)
        {
            var cleaned = CleanMac(hex);
            return cleaned.Length == 12 ? string.Join(':', Enumerable.Range(0, 6).Select(i => cleaned.Substring(i * 2, 2))) : hex ?? string.Empty;
        }

        public string MaskProfile(string? profile)
        {
            var cleaned = (profile ?? string.Empty).Trim();
            return cleaned.Length == 0 ? string.Empty : cleaned.Length <= 4 ? "***" : "***" + cleaned[^4..];
        }

        public bool IsValidGateway(string? gateway) => string.IsNullOrWhiteSpace(gateway) || ResolveGatewayUri(gateway, string.Empty) is not null;

        public Uri? ResolveGatewayUri(string? gateway, string portalUrl)
        {
            var raw = string.IsNullOrWhiteSpace(gateway) ? portalUrl : gateway.Trim();
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) raw = "http://" + raw;
            return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
                ? new Uri($"{uri.Scheme}://{uri.Authority}/")
                : null;
        }

        public async Task<NetworkExtensionConnectResult> ConnectAsync(NetworkExtensionConnectContext context, CancellationToken cancellationToken = default)
        {
            var accounts = ParseProfiles(context.ProfilesText);
            if (accounts.Count == 0)
            {
                accounts = _builtIn;
            }
            if (accounts.Count == 0)
            {
                return new NetworkExtensionConnectResult(false, "扩展未正确加载", null, null, []);
            }

            var gateway = ResolveGatewayUri(context.Gateway, context.PortalUrl)!;
            var mac = CleanMac(context.MacOverride) is { Length: 12 } ov ? ov : "021122334455";
            var root = gateway.AbsoluteUri.TrimEnd('/');
            var attempts = new List<Dictionary<string, object?>>();
            foreach (var account in accounts)
            {
                context.ValidateBeforeRequest?.Invoke();
                var loginUrl = $"{root}/eportal/portal/login/index?login_method=0&user_account={Uri.EscapeDataString(account)}&wlan_user_ip={Uri.EscapeDataString(context.LocalIp)}&wlan_user_mac={mac}";
                var (status, _) = await context.HttpSendAsync(loginUrl, HttpMethod.Get, cancellationToken).ConfigureAwait(false);
                attempts.Add(new Dictionary<string, object?>(StringComparer.Ordinal) { ["username"] = MaskProfile(account), ["status_code"] = status, ["accepted"] = status == 200 });
                if (await context.ProbeInternetAsync(cancellationToken).ConfigureAwait(false))
                {
                    return new NetworkExtensionConnectResult(true, $"校园网已连接（{MaskProfile(account)}）", account, mac, attempts);
                }

                var logoutUrl = $"{root}/eportal/portal/logout/index?login_method=0&user_account={Uri.EscapeDataString(account)}&wlan_user_ip={Uri.EscapeDataString(context.LocalIp)}";
                await context.HttpSendAsync(logoutUrl, HttpMethod.Get, cancellationToken).ConfigureAwait(false);
            }

            return new NetworkExtensionConnectResult(false, "认证返回通过但外网不可达", null, mac, attempts);
        }

        public async Task<bool> DisconnectAsync(NetworkExtensionDisconnectContext context, CancellationToken cancellationToken = default)
        {
            var gateway = ResolveGatewayUri(context.Gateway, context.PortalUrl);
            if (gateway is null || string.IsNullOrWhiteSpace(context.Profile) || string.IsNullOrWhiteSpace(context.LocalIp)) return false;
            var root = gateway.AbsoluteUri.TrimEnd('/');
            var logoutUrl = $"{root}/eportal/portal/logout/index?login_method=0&user_account={Uri.EscapeDataString(context.Profile)}&wlan_user_ip={Uri.EscapeDataString(context.LocalIp)}";
            await context.HttpSendAsync(logoutUrl, HttpMethod.Get, cancellationToken).ConfigureAwait(false);
            return true;
        }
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
        var challengeId = WebHostTestJson.GetData(doc).GetProperty("challenge_id").GetString()!;
        var submit = await client.PostAsJsonAsync("/api/auth/captcha", new
        {
            challenge_id = challengeId,
            captcha_code = "1234",
        });
        using var submitDoc = await WebHostTestJson.ReadJsonAsync(submit);
        return WebHostTestJson.GetData(submitDoc).GetProperty("session_id").GetString()!;
    }

    private sealed class FakeExtensionCommandExecutor : INetworkCommandExecutor
    {
        private const string IpConfigSample = """
Windows IP Configuration

Wireless LAN adapter WLAN:

   Connection-specific DNS Suffix  . :
   IPv4 Address. . . . . . . . . . . : 10.10.2.88
   Subnet Mask . . . . . . . . . . . : 255.255.255.0
   Default Gateway . . . . . . . . . : 10.10.2.1
""";

        public Task<NetworkCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (string.Equals(fileName, "ipconfig", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new NetworkCommandResult(0, IpConfigSample, string.Empty));
            }

            return Task.FromResult(new NetworkCommandResult(0, "ok", string.Empty));
        }
    }

    private sealed class FakeExtensionNetworkHandler : HttpMessageHandler
    {
        private bool _internetUnlocked;
        public List<string> LoginAccounts { get; } = new();
        public List<string> LogoutAccounts { get; } = new();
        public List<string> Macs { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "10.1.99.100" && uri.AbsolutePath.Contains("/login/index", StringComparison.OrdinalIgnoreCase))
            {
                var query = ParseQuery(uri.Query);
                var account = query["user_account"];
                LoginAccounts.Add(account);
                if (query.TryGetValue("wlan_user_mac", out var mac))
                {
                    Macs.Add(mac);
                }

                // 18000000001 simulates fake-auth (result=1 without internet); 18000000002 unlocks internet.
                _internetUnlocked = account == "18000000002";
                return Task.FromResult(JsonResponse(uri, "dr1003({\"result\":1,\"msg\":\"Portal auth success\"})"));
            }

            if (uri.Host == "10.1.99.100" && uri.AbsolutePath.Contains("/logout/index", StringComparison.OrdinalIgnoreCase))
            {
                var query = ParseQuery(uri.Query);
                LogoutAccounts.Add(query["user_account"]);
                _internetUnlocked = false;
                return Task.FromResult(JsonResponse(uri, "dr1004({\"result\":1,\"msg\":\"logout ok\"})"));
            }

            if (uri.Host is "10.1.99.100" or "10.199.199.199")
            {
                return Task.FromResult(HtmlResponse(uri, "<html><body>ePortal Portal Page</body></html>"));
            }

            return Task.FromResult(_internetUnlocked
                ? HtmlResponse(uri, "<html><body>ok</body></html>")
                : HtmlResponse(uri, "<html><body>Dr.COM 注销页</body></html>"));
        }

        private static Dictionary<string, string> ParseQuery(string rawQuery)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in rawQuery.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                result[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty;
            }

            return result;
        }

        private static HttpResponseMessage HtmlResponse(Uri uri, string body) => new(HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, uri),
            Content = new StringContent(body, Encoding.UTF8, "text/html"),
        };

        private static HttpResponseMessage JsonResponse(Uri uri, string body) => new(HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, uri),
            Content = new StringContent(body, Encoding.UTF8, "application/javascript"),
        };
    }
}
