using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xke.Core.Network;

namespace Xke.WebHost.Bandwidth;

public sealed class BandwidthComponentClient : IBandwidthComponentClient
{
    private readonly BandwidthComponentOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private FileStream? _pinnedReadHandle;
    private string? _pipeName;
    private string? _controlToken;
    private bool _disposed;

    public BandwidthComponentClient(BandwidthComponentOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public Task<JsonElement> GetStatusAsync(CancellationToken cancellationToken = default)
        => SendOperationAsync("status", null, cancellationToken);

    public Task<JsonElement> GetConfigAsync(CancellationToken cancellationToken = default)
        => SendOperationAsync("config", null, cancellationToken);

    public Task<JsonElement> SaveConfigAsync(JsonElement config, CancellationToken cancellationToken = default)
        => SendOperationAsync("save", new Dictionary<string, object?> { ["config"] = config }, cancellationToken);

    public Task<JsonElement> CheckAsync(string? interfaceName, string[]? ips, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(interfaceName))
        {
            payload["interface_name"] = interfaceName.Trim();
        }

        if (ips is not null)
        {
            payload["ips"] = ips;
        }

        return SendOperationAsync("check", payload, cancellationToken);
    }

    public Task<JsonElement> StartAsync(bool replaceExistingProxy, CancellationToken cancellationToken = default)
        => SendOperationAsync("start", new Dictionary<string, object?> { ["replace_existing_proxy"] = replaceExistingProxy }, cancellationToken);

    public Task<JsonElement> StopAsync(CancellationToken cancellationToken = default)
        => SendOperationAsync("stop", null, cancellationToken);

    public Task<JsonElement> SetSystemProxyAsync(bool enabled, bool replaceExistingProxy, CancellationToken cancellationToken = default)
        => SendOperationAsync(
            "sysproxy",
            new Dictionary<string, object?>
            {
                ["enabled"] = enabled,
                ["replace_existing_proxy"] = replaceExistingProxy,
            },
            cancellationToken);

    public Task<JsonElement> ApplyAddressesAsync(string interfaceName, string[] ips, CancellationToken cancellationToken = default)
        => ExecuteAddressCommandAsync("addresses-apply", interfaceName, ips, cancellationToken);

    public Task<JsonElement> CleanAddressesAsync(string interfaceName, CancellationToken cancellationToken = default)
        => ExecuteAddressCommandAsync("addresses-clean", interfaceName, null, cancellationToken);

    private async Task<JsonElement> ExecuteAddressCommandAsync(
        string command,
        string interfaceName,
        string[]? ips,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is { HasExited: false } && _pipeName is not null && _controlToken is not null)
            {
                var status = await SendOverPipeAsync("status", null, cancellationToken).ConfigureAwait(false);
                if (status.TryGetProperty("running", out var runningProp) && runningProp.ValueKind == JsonValueKind.True)
                {
                    throw new NetworkException(409, "请先停止带宽聚合再修改源 IP");
                }

                var fastResult = await TryShortCircuitAddressCommandAsync(command, interfaceName, ips, cancellationToken).ConfigureAwait(false);
                if (fastResult is { } cached)
                {
                    return cached;
                }
            }

            var (dir, exe, validationStream) = await ValidateComponentPackageAsync(cancellationToken).ConfigureAwait(false);
            using var validationLock = validationStream;
            Directory.CreateDirectory(_options.DataDirectory);
            var resultFile = Path.Combine(_options.DataDirectory, $"addr-{Guid.NewGuid():N}.json");
            try
            {
                var args = new List<string>
                {
                    command,
                    "--data", _options.DataDirectory,
                    "--interface", interfaceName,
                    "--result-file", resultFile,
                };
                if (ips is { Length: > 0 })
                {
                    args.Add("--ips");
                    args.Add(string.Join(",", ips));
                }

                if (OperatingSystem.IsWindows() && !IsUserAnAdmin())
                {
                    return await RunElevatedAddressCommandAsync(exe, dir, args, resultFile, cancellationToken).ConfigureAwait(false);
                }

                var directPsi = new ProcessStartInfo
                {
                    FileName = exe,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    WorkingDirectory = dir,
                };
                foreach (var arg in args)
                {
                    directPsi.ArgumentList.Add(arg);
                }

                using var direct = Process.Start(directPsi) ?? throw new NetworkException(502, "无法启动带宽聚合组件");
                var stdErrTask = direct.StandardError.ReadToEndAsync(cancellationToken);
                var stdOutTask = direct.StandardOutput.ReadToEndAsync(cancellationToken);
                await direct.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                var stdErr = (await stdErrTask.ConfigureAwait(false)).Trim();
                _ = await stdOutTask.ConfigureAwait(false);

                if (direct.ExitCode == 5)
                {
                    if (File.Exists(resultFile))
                    {
                        File.Delete(resultFile);
                    }

                    return await RunElevatedAddressCommandAsync(exe, dir, args, resultFile, cancellationToken).ConfigureAwait(false);
                }

                return await ReadAddressResultAsync(resultFile, direct.ExitCode, stdErr, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (File.Exists(resultFile))
                    {
                        File.Delete(resultFile);
                    }
                }
                catch
                {
                    // Ignore best-effort cleanup on temporary result file.
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<JsonElement?> TryShortCircuitAddressCommandAsync(
        string command,
        string interfaceName,
        string[]? ips,
        CancellationToken cancellationToken)
    {
        var bundle = await SendOverPipeAsync("config", null, cancellationToken).ConfigureAwait(false);
        if (!bundle.TryGetProperty("interfaces", out var ifacesProp) || ifacesProp.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string[]? nicIps = null;
        foreach (var item in ifacesProp.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var name = item.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
            if (!string.Equals(id, interfaceName, StringComparison.Ordinal)
                && !string.Equals(name, interfaceName, StringComparison.Ordinal))
            {
                continue;
            }

            if (item.TryGetProperty("ipv4", out var ipv4Prop) && ipv4Prop.ValueKind == JsonValueKind.Array)
            {
                nicIps = ipv4Prop.EnumerateArray()
                    .Where(v => v.ValueKind == JsonValueKind.String)
                    .Select(v => v.GetString() ?? string.Empty)
                    .ToArray();
            }
            break;
        }

        if (nicIps is null)
        {
            return null;
        }

        var managedOnNic = bundle.TryGetProperty("managed_ips", out var managedProp) && managedProp.ValueKind == JsonValueKind.Array
            ? managedProp.EnumerateArray()
                .Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => v.GetString() ?? string.Empty)
                .Where(ip => nicIps.Contains(ip, StringComparer.Ordinal))
                .ToArray()
            : [];

        var pendingOnNic = bundle.TryGetProperty("pending_ips", out var pendingProp) && pendingProp.ValueKind == JsonValueKind.Array
            ? pendingProp.EnumerateArray()
                .Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => v.GetString() ?? string.Empty)
                .Where(ip => nicIps.Contains(ip, StringComparer.Ordinal))
                .ToArray()
            : [];

        if (string.Equals(command, "addresses-clean", StringComparison.Ordinal))
        {
            if (managedOnNic.Length > 0 || nicIps.Length > 1)
            {
                return null;
            }

            return JsonSerializer.SerializeToElement(new
            {
                ok = true,
                elevating = false,
                interface_name = interfaceName,
                added = Array.Empty<string>(),
                existed = Array.Empty<string>(),
                removed = Array.Empty<string>(),
                missing = Array.Empty<string>(),
                message = "没有可清理的附加源 IP",
            });
        }

        if (string.Equals(command, "addresses-apply", StringComparison.Ordinal) && ips is { Length: > 0 })
        {
            var requested = ips.ToHashSet(StringComparer.Ordinal);
            var hasMissing = ips.Any(ip => !nicIps.Contains(ip, StringComparer.Ordinal));
            var hasSuperseded = managedOnNic.Any(ip => !requested.Contains(ip));
            var hasPending = pendingOnNic.Any(ip => requested.Contains(ip));
            if (hasMissing || hasSuperseded || hasPending)
            {
                return null;
            }

            return JsonSerializer.SerializeToElement(new
            {
                ok = true,
                elevating = false,
                interface_name = interfaceName,
                added = Array.Empty<string>(),
                existed = ips,
                removed = Array.Empty<string>(),
                missing = Array.Empty<string>(),
                message = "源 IP 已就绪",
            });
        }

        return null;
    }

    private static async Task<JsonElement> RunElevatedAddressCommandAsync(
        string exe,
        string dir,
        IReadOnlyList<string> args,
        string resultFile,
        CancellationToken cancellationToken)
    {
        var elevatedPsi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = dir,
        };
        foreach (var arg in args)
        {
            elevatedPsi.ArgumentList.Add(arg);
        }

        Process? elevated;
        try
        {
            elevated = Process.Start(elevatedPsi) ?? throw new NetworkException(502, "无法启动管理员权限授权进程");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new NetworkException(409, "已取消管理员授权");
        }

        using (elevated)
        {
            await elevated.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return await ReadAddressResultAsync(resultFile, elevated.ExitCode, string.Empty, cancellationToken).ConfigureAwait(false);
        }
    }

    [DllImport("shell32.dll")]
    private static extern bool IsUserAnAdmin();

    private static async Task<JsonElement> ReadAddressResultAsync(
        string resultFile,
        int exitCode,
        string stdErr,
        CancellationToken cancellationToken)
    {
        if (File.Exists(resultFile))
        {
            var raw = await File.ReadAllTextAsync(resultFile, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
            var message = root.TryGetProperty("message", out var msgProp) ? msgProp.GetString() : null;
            if (!ok || exitCode != 0)
            {
                throw new NetworkException(409, string.IsNullOrWhiteSpace(message) ? "源 IP 操作未完成" : message!);
            }

            var payload = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var prop in root.EnumerateObject())
            {
                payload[prop.Name] = prop.Value.Clone();
            }

            payload["elevating"] = JsonDocument.Parse("false").RootElement.Clone();
            return JsonSerializer.SerializeToElement(payload);
        }

        if (exitCode != 0)
        {
            throw new NetworkException(409, string.IsNullOrWhiteSpace(stdErr) ? "源 IP 操作未完成" : stdErr);
        }

        throw new NetworkException(502, "带宽聚合组件未返回源 IP 操作结果");
    }

    private async Task<JsonElement> SendOperationAsync(
        string operation,
        Dictionary<string, object?>? fields,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await EnsureRunningAsync(cancellationToken).ConfigureAwait(false);
            return await SendOverPipeAsync(operation, fields, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(string Dir, string Exe, FileStream Stream)> ValidateComponentPackageAsync(CancellationToken cancellationToken)
    {
        var dir = Path.GetFullPath(_options.ComponentDirectory);
        var exe = Path.GetFullPath(_options.ExecutablePath);
        if (!Directory.Exists(dir) || !File.Exists(exe)
            || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0
            || (File.GetAttributes(exe) & FileAttributes.ReparsePoint) != 0)
        {
            throw new NetworkException(501, "带宽聚合组件不可用");
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            var attrs = File.GetAttributes(entry);
            if ((attrs & FileAttributes.ReparsePoint) != 0 || (attrs & FileAttributes.Directory) != 0)
            {
                throw new NetworkException(501, "带宽聚合组件目录存在不受信任条目");
            }

            var name = Path.GetFileName(entry);
            if (!string.Equals(name, "Xke.BandwidthHost.exe", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "component.json", StringComparison.OrdinalIgnoreCase))
            {
                throw new NetworkException(501, "带宽聚合组件包包含额外未批准文件");
            }
        }

        // Hold shared read lock before verifying SHA256 so executable bytes stay pinned across spawn.
        var stream = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            if (!string.Equals(actualHash, _options.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new NetworkException(501, "带宽聚合组件校验未通过");
            }

            return (dir, exe, stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private async Task EnsureRunningAsync(CancellationToken cancellationToken)
    {
        if (_process is { HasExited: false } && _pipeName is not null && _controlToken is not null)
        {
            return;
        }

        CleanupProcessHandle();

        var (dir, exe, stream) = await ValidateComponentPackageAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_options.DataDirectory);
            var pipeName = "xke-bandwidth-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var parent = Process.GetCurrentProcess();

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = dir,
            };
            psi.ArgumentList.Add("serve");
            psi.ArgumentList.Add("--data");
            psi.ArgumentList.Add(_options.DataDirectory);
            psi.ArgumentList.Add("--pipe");
            psi.ArgumentList.Add(pipeName);
            psi.ArgumentList.Add("--parent");
            psi.ArgumentList.Add(parent.Id.ToString());
            psi.ArgumentList.Add("--parent-start");
            psi.ArgumentList.Add(parent.StartTime.ToUniversalTime().Ticks.ToString());
            psi.Environment["XKE_BANDWIDTH_CONTROL_TOKEN"] = token;

            var process = Process.Start(psi) ?? throw new NetworkException(502, "无法启动带宽聚合组件");
            _pinnedReadHandle = stream;
            _process = process;
            _pipeName = pipeName;
            _controlToken = token;
            process.OutputDataReceived += (_, _) => { };
            process.BeginOutputReadLine();

            var hello = await SendOverPipeAsync("hello", null, cancellationToken).ConfigureAwait(false);
            if (!hello.TryGetProperty("component_id", out var cid)
                || !string.Equals(cid.GetString(), "xke.bandwidth", StringComparison.Ordinal)
                || !hello.TryGetProperty("protocol_version", out var proto)
                || proto.GetInt32() != 1)
            {
                throw new NetworkException(502, "带宽聚合组件握手不匹配");
            }
        }
        catch
        {
            CleanupProcessHandle();
            stream.Dispose();
            throw;
        }
    }

    private async Task<JsonElement> SendOverPipeAsync(
        string operation,
        Dictionary<string, object?>? fields,
        CancellationToken cancellationToken)
    {
        var pipeName = _pipeName ?? throw new NetworkException(501, "带宽聚合管道未初始化");
        var token = _controlToken ?? throw new NetworkException(501, "带宽聚合令牌未初始化");

        Exception? lastConnectError = null;
        NamedPipeClientStream? pipe = null;
        for (var attempt = 0; attempt < 25; attempt++)
        {
            if (_process is { HasExited: true })
            {
                var detail = string.Empty;
                try
                {
                    detail = (await _process.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false)).Trim();
                }
                catch
                {
                    // Best-effort diagnostic read.
                }

                throw new NetworkException(502, string.IsNullOrWhiteSpace(detail) ? "带宽聚合组件已退出" : $"带宽聚合组件已退出：{detail}");
            }

            var candidate = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await candidate.ConnectAsync(350, cancellationToken).ConfigureAwait(false);
                pipe = candidate;
                break;
            }
            catch (TimeoutException ex)
            {
                lastConnectError = ex;
                candidate.Dispose();
                await Task.Delay(80, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                candidate.Dispose();
                throw;
            }
        }

        if (pipe is null)
        {
            throw new NetworkException(502, $"无法连接带宽聚合组件：{lastConnectError?.Message ?? "超时"}");
        }

        using (pipe)
        {
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);

            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["protocol_version"] = 1,
                ["operation"] = operation,
                ["token"] = token,
            };
            if (fields is not null)
            {
                foreach (var pair in fields)
                {
                    payload[pair.Key] = pair.Value;
                }
            }

            var json = JsonSerializer.Serialize(payload);
            await writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);

            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new NetworkException(502, "带宽聚合组件未返回响应");
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okProp) || !okProp.GetBoolean())
            {
                var errorMsg = root.TryGetProperty("error", out var errProp) ? errProp.GetString() : null;
                throw new NetworkException(400, string.IsNullOrWhiteSpace(errorMsg) ? "带宽聚合操作失败" : errorMsg!);
            }

            return root.TryGetProperty("data", out var dataProp)
                ? dataProp.Clone()
                : JsonDocument.Parse("{}").RootElement.Clone();
        }
    }

    private void CleanupProcessHandle()
    {
        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: false);
                }
            }
            catch
            {
                // Ignore already exited processes.
            }

            _process.Dispose();
            _process = null;
        }

        _pinnedReadHandle?.Dispose();
        _pinnedReadHandle = null;
        _pipeName = null;
        _controlToken = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var acquired = await _gate.WaitAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false);
        try
        {
            if (_process is { HasExited: false } && _pipeName is not null && _controlToken is not null)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
                    await SendOverPipeAsync("shutdown", null, cts.Token).ConfigureAwait(false);
                    await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Fall back to process termination if pipe shutdown times out.
                }
            }

            CleanupProcessHandle();
        }
        finally
        {
            if (acquired)
            {
                _gate.Release();
                _gate.Dispose();
            }
        }
    }
}
