using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xke.Bandwidth;

return await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
    string Option(string key, string fallback) { var i = Array.IndexOf(args, key); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
    var resultFile = Option("--result-file", "");
    try {
        var command = args.FirstOrDefault() ?? "help";
        if (command == "help") {
            Console.WriteLine("Xke.BandwidthHost 0.1.0 / protocol 1\ninspect | init | validate | serve | status | config | save --config <file> | check | start [--replace-proxy] | stop | shutdown | recover\naddresses-inspect | addresses-apply --ips <list> | addresses-clean --interface <name-or-id>\n--data <directory>\nserve: protected named-pipe control; no proxy starts until an explicit start request.\nNo automatic elevation, gateway, DNS or address changes."); return 0;
        }
        if (command == "inspect") {
            Print(new { protocol_version = Wire.Version, interfaces = Adapters.Inspect() }); return 0;
        }
        var root = Option("--data", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XKE", "Bandwidth"));
        var pipeName = Option("--pipe", "xke-bandwidth-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).ToUpperInvariant())))[..24]);
        if (pipeName.Length > 100 || !pipeName.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) throw new ArgumentException("管道名无效");
        var controlToken = Environment.GetEnvironmentVariable("XKE_BANDWIDTH_CONTROL_TOKEN");
        if (command == "watch") {
            if (!OperatingSystem.IsWindows()) return 1;
            if (!int.TryParse(Option("--parent", ""), out var pid) || !long.TryParse(Option("--parent-start", ""), out var ticks)) throw new ArgumentException("无效父进程标记");
            await ParentWatch.WaitForExitAsync(pid, ticks, CancellationToken.None);
            // A newer instance may have acquired the lease. Never restore underneath it.
            try {
                var recoveryFiles = new StateFiles(root);
                for (var attempt = 0; attempt < 20; attempt++) {
                    try {
                        using var recoveryOwner = recoveryFiles.AcquireLease();
                        return new SystemProxyLease(recoveryFiles, new WindowsSystemProxy()).Restore() ? 0 : 1;
                    } catch (IOException) when (attempt < 19) { await Task.Delay(100); }
                }
                return 1;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 1; }
        }
        if (command is "status" or "stop" or "start" or "shutdown" or "config" or "save" or "check") {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(3000);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
            object request;
            if (command == "save") {
                var configPath = Option("--config", "");
                if (configPath.Length == 0 || new FileInfo(configPath).Length > 65536) throw new ArgumentException("需要有效--config文件");
                request = new { protocol_version = Wire.Version, operation = command,
                    config = JsonSerializer.Deserialize<AggregationConfig>(File.ReadAllText(configPath), Wire.Json) };
            } else request = new { protocol_version = Wire.Version, operation = command, replace_existing_proxy = args.Contains("--replace-proxy") };
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, Compact()));
            using var responseDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var resultLine = await ReadBoundedLine(reader, responseDeadline.Token);
            Console.WriteLine(resultLine);
            using var result = JsonDocument.Parse(resultLine ?? throw new IOException("组件未返回响应"));
            return result.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean() ? 0 : 1;
        }
        var files = new StateFiles(root);
        if (command is "addresses-apply" or "addresses-clean" or "addresses-inspect") {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows组件；核心可在隔离测试中跨平台运行");
            var platform = new WindowsAddressPlatform(); var name = Option("--interface", "");
            if (name.Length == 0) throw new ArgumentException("请先选择物理网卡");
            if (command == "addresses-inspect") { Print(platform.Inspect(name)); return 0; }
            using var addressLease = files.AcquireAddressLease();
            var manager = new AddressManager(files, platform);
            var result = command == "addresses-clean" ? manager.Clean(name)
                : manager.Apply(name, Option("--ips", "").Split(',', StringSplitOptions.RemoveEmptyEntries));
            if (resultFile.Length > 0) WriteCommandResult(resultFile, result);
            Print(result); return result.Ok ? 0 : result.NeedAdmin ? 5 : 1;
        }
        using var lease = files.AcquireLease();
        if (command == "init") {
            if (files.Read<AggregationConfig>("config.json") is not null) throw new InvalidOperationException("配置已存在，未覆盖");
            files.Write("config.json", new AggregationConfig()); Print(new { ok = true, path = root }); return 0;
        }
        if (command == "validate") {
            var config = files.Read<AggregationConfig>("config.json") ?? throw new InvalidOperationException("请先init");
            var ips = config.Validate(); Print(new { ok = true, source_count = ips.Length, configured = ips.Length > 0 }); return 0;
        }
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows组件；核心可在隔离测试中跨平台运行");
        if (command == "recover") {
            Print(new { ok = new SystemProxyLease(files, new WindowsSystemProxy()).Restore() }); return 0;
        }
        if (command != "serve") throw new ArgumentException("未知命令");
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        await using var runtime = new AggregationRuntime(files, new WindowsSystemProxy());
        runtime.Config.Validate();
        // An unelevated, short-lived observer can recover the HKCU proxy if this host dies.
        // It exits after this host; no service, scheduled task, startup registration or UAC.
        StartRecoveryWatch(root);
        Task? parentWatch = null;
        if (int.TryParse(Option("--parent", ""), out var ownerPid) && long.TryParse(Option("--parent-start", ""), out var ownerTicks)) {
            parentWatch = Task.Run(async () => { await ParentWatch.WaitForExitAsync(ownerPid, ownerTicks, stop.Token); stop.Cancel(); });
        }
        // A stale journal must be resolved explicitly before starting a new global lease.
        Print(new { protocol_version = Wire.Version, pipe = pipeName, state = runtime.Snapshot() });
        while (!stop.IsCancellationRequested) {
            await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try {
                await pipe.WaitForConnectionAsync(stop.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                // One sequential client, bounded request time and size. The current-user pipe is the control plane;
                // the open loopback proxy ports cannot change configuration or execute commands.
                while (pipe.IsConnected && !stop.IsCancellationRequested) {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    var line = await ReadBoundedLine(reader, deadline.Token); if (line is null) break;
                    object response;
                    try {
                        using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 32 });
                        var request = document.RootElement;
                        if (controlToken is not null && (!request.TryGetProperty("token", out var suppliedToken)
                            || suppliedToken.ValueKind != JsonValueKind.String || !CryptographicOperations.FixedTimeEquals(
                                SHA256.HashData(Encoding.UTF8.GetBytes(controlToken)), SHA256.HashData(Encoding.UTF8.GetBytes(suppliedToken.GetString()!)))))
                            throw new InvalidOperationException("控制请求未获授权");
                        if (request.GetProperty("protocol_version").GetInt32() != Wire.Version) throw new NotSupportedException("协议版本不兼容");
                        var operation = request.GetProperty("operation").GetString();
                        switch (operation) {
                            case "hello": response = new { component_id = "xke.bandwidth", protocol_version = Wire.Version, component_version = "0.2.0", capabilities = new[] { "http", "socks5_connect", "round_robin", "least_conn", "weighted", "random", "system_proxy", "source_binding", "address_management" } }; break;
                            case "status": response = runtime.Snapshot(); break;
                            case "config": response = runtime.ConfigBundle(); break;
                            case "check": response = await runtime.CheckAsync(deadline.Token,
                                request.TryGetProperty("interface_name", out var selectedInterface) ? selectedInterface.GetString() : null,
                                request.TryGetProperty("ips", out var selectedIps) ? selectedIps.Deserialize<string[]>(Wire.Json) : null); break;
                            case "sysproxy":
                                await runtime.SetSystemProxyAsync(request.GetProperty("enabled").GetBoolean(),
                                    request.TryGetProperty("replace_existing_proxy", out var replaceProxy) && replaceProxy.GetBoolean(), deadline.Token);
                                response = runtime.Snapshot(); break;
                            case "save":
                                await runtime.SaveAsync(request.GetProperty("config").Deserialize<AggregationConfig>(Wire.Json) ?? throw new ArgumentException("缺少配置"), deadline.Token);
                                response = runtime.ConfigBundle(); break;
                            case "start":
                                await runtime.StartAsync(request.TryGetProperty("replace_existing_proxy", out var replace) && replace.GetBoolean(), deadline.Token);
                                response = runtime.Snapshot(); break;
                            case "stop": await runtime.StopAsync(deadline.Token); response = runtime.Snapshot(); break;
                            case "shutdown": await runtime.StopAsync(deadline.Token); response = runtime.Snapshot(); stop.Cancel(); break;
                            default: throw new NotSupportedException("未知操作；IP管理及UDP尚未交付，未做系统修改");
                        }
                        response = new { ok = true, data = response };
                    } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or NotSupportedException or JsonException
                        or KeyNotFoundException or FormatException or System.Net.Sockets.SocketException or UnauthorizedAccessException or OperationCanceledException) {
                        response = new { ok = false, error = ex.Message };
                    }
                    await writer.WriteLineAsync(JsonSerializer.Serialize(response, Compact()));
                }
            } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException) { /* isolate invalid/disconnected clients */ }
            if (parentWatch is not null && stop.IsCancellationRequested) {
                try { await parentWatch.ConfigureAwait(false); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
        return 0;
    } catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or NotSupportedException or JsonException
        or TimeoutException or System.Net.Sockets.SocketException or UnauthorizedAccessException) {
        if (resultFile.Length > 0) {
            try { WriteCommandResult(resultFile, new { ok = false, need_admin = false, message = ex.Message }); } catch { }
        }
        Console.Error.WriteLine(ex.Message); return 1;
    }
}
static void StartRecoveryWatch(string root)
{
    var executable = Environment.ProcessPath ?? throw new IOException("无法确定组件路径");
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
    if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Xke.BandwidthHost.dll"));
    foreach (var arg in new[] { "watch", "--data", root, "--parent", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "--parent-start", Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) }) start.ArgumentList.Add(arg);
    using var process = Process.Start(start) ?? throw new IOException("无法启动恢复监督进程");
}
static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, Wire.Json));
static void WriteCommandResult(string path, object value)
{
    var full = Path.GetFullPath(path);
    var dir = Path.GetDirectoryName(full) ?? throw new ArgumentException("无效结果文件路径");
    Directory.CreateDirectory(dir);
    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new IOException("结果目录不能是链接");
    var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try {
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Wire.Json), new UTF8Encoding(false));
        File.Move(temp, full, true);
    } finally {
        if (File.Exists(temp)) File.Delete(temp);
    }
}
static JsonSerializerOptions Compact() => new(Wire.Json) { WriteIndented = false };
static async Task<string?> ReadBoundedLine(StreamReader reader, CancellationToken token)
{
    var result = new StringBuilder(); var buffer = new char[1];
    while (result.Length <= 65536) {
        if (await reader.ReadAsync(buffer.AsMemory(), token) == 0) return result.Length == 0 ? null : throw new IOException("未完成控制消息");
        if (buffer[0] == '\n') return result.ToString();
        result.Append(buffer[0]);
    }
    throw new IOException("控制消息过大");
}
