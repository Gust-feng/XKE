using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Xke.WebHost.Bandwidth;

namespace Xke.WebHost;

public static partial class XkeWebHostApplication
{
    private static void MapBandwidthRoutes(WebApplication app)
    {
        var agg = app.MapGroup("/api/network/aggregation");

        agg.MapGet("", async (BandwidthBridge bridge, HttpContext context) =>
        {
            var data = await bridge.GetStateAsync(ResolveSessionId(context), context.RequestAborted);
            return Ok("带宽聚合状态", data);
        });

        agg.MapGet("/config", async (BandwidthBridge bridge, HttpContext context) =>
        {
            var data = await bridge.GetConfigAsync(ResolveSessionId(context), context.RequestAborted);
            return Ok("带宽聚合配置", data);
        });

        agg.MapPost("/config", async (JsonElement body, BandwidthBridge bridge, HttpContext context) =>
        {
            var data = await bridge.SaveConfigAsync(ResolveSessionId(context), body, context.RequestAborted);
            return Ok("带宽聚合配置已保存", data);
        });

        agg.MapPost("/check", async (JsonElement? body, BandwidthBridge bridge, HttpContext context) =>
        {
            string? iface = null;
            string[]? ips = null;
            if (body is { ValueKind: JsonValueKind.Object } obj)
            {
                if (obj.TryGetProperty("interface_name", out var ifaceProp) && ifaceProp.ValueKind == JsonValueKind.String)
                {
                    iface = ifaceProp.GetString();
                }

                if (obj.TryGetProperty("ips", out var ipsProp) && ipsProp.ValueKind == JsonValueKind.Array)
                {
                    ips = ipsProp.EnumerateArray()
                        .Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString() ?? string.Empty)
                        .ToArray();
                }
            }

            var data = await bridge.CheckAsync(ResolveSessionId(context), iface, ips, context.RequestAborted);
            return Ok("拨测完成", data);
        });

        agg.MapPost("/start", async (JsonElement? body, BandwidthBridge bridge, HttpContext context) =>
        {
            var replace = body is { ValueKind: JsonValueKind.Object } obj
                && obj.TryGetProperty("replace_existing_proxy", out var replaceProp)
                && replaceProp.ValueKind == JsonValueKind.True;
            var data = await bridge.StartAsync(ResolveSessionId(context), replace, context.RequestAborted);
            return Ok("带宽聚合已开启", data);
        });

        agg.MapPost("/stop", async (BandwidthBridge bridge, HttpContext context) =>
        {
            var data = await bridge.StopAsync(ResolveSessionId(context), context.RequestAborted);
            return Ok("带宽聚合已停止", data);
        });

        agg.MapPost("/sysproxy", async (JsonElement body, BandwidthBridge bridge, HttpContext context) =>
        {
            var enabled = body.ValueKind == JsonValueKind.Object && (
                (body.TryGetProperty("enabled", out var enabledProp) && enabledProp.ValueKind == JsonValueKind.True)
                || (body.TryGetProperty("action", out var actionProp) && string.Equals(actionProp.GetString(), "on", StringComparison.OrdinalIgnoreCase)));
            var replace = body.ValueKind == JsonValueKind.Object
                && body.TryGetProperty("replace_existing_proxy", out var replaceProp)
                && replaceProp.ValueKind == JsonValueKind.True;
            var data = await bridge.SetSystemProxyAsync(ResolveSessionId(context), enabled, replace, context.RequestAborted);
            return Ok(enabled ? "系统代理已开启" : "系统代理已关闭", data);
        });

        agg.MapPost("/ips/apply", async (JsonElement body, BandwidthBridge bridge, HttpContext context) =>
        {
            var iface = body.ValueKind == JsonValueKind.Object
                && body.TryGetProperty("interface_name", out var ifaceProp)
                && ifaceProp.ValueKind == JsonValueKind.String
                ? ifaceProp.GetString() ?? string.Empty
                : string.Empty;
            var ips = body.ValueKind == JsonValueKind.Object
                && body.TryGetProperty("ips", out var ipsProp)
                && ipsProp.ValueKind == JsonValueKind.Array
                ? ipsProp.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .ToArray()
                : [];
            var data = await bridge.ApplyAddressesAsync(ResolveSessionId(context), iface, ips, context.RequestAborted);
            return Ok(ExtractMessage(data, "源 IP 已应用"), data);
        });

        agg.MapPost("/ips/clean", async (JsonElement body, BandwidthBridge bridge, HttpContext context) =>
        {
            var iface = body.ValueKind == JsonValueKind.Object
                && body.TryGetProperty("interface_name", out var ifaceProp)
                && ifaceProp.ValueKind == JsonValueKind.String
                ? ifaceProp.GetString() ?? string.Empty
                : string.Empty;
            var data = await bridge.CleanAddressesAsync(ResolveSessionId(context), iface, context.RequestAborted);
            return Ok(ExtractMessage(data, "已清理附加源 IP"), data);
        });
    }

    private static string ExtractMessage(JsonElement data, string fallback)
        => data.ValueKind == JsonValueKind.Object
           && data.TryGetProperty("message", out var msgProp)
           && msgProp.ValueKind == JsonValueKind.String
           && !string.IsNullOrWhiteSpace(msgProp.GetString())
            ? msgProp.GetString()!
            : fallback;
}
