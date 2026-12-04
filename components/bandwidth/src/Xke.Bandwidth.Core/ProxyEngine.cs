using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Xke.Bandwidth;

public sealed class ProxyEngine : IAsyncDisposable
{
    private readonly ConnectionPool _pool;
    private readonly TcpListener _http, _socks;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<long, TcpClient> _clients = new();
    private readonly ConcurrentDictionary<long, Task> _sessions = new();
    private Task[] _loops = [];
    private long _id;
    public ProxyEngine(AggregationConfig config, ConnectionPool pool)
    {
        _pool = pool;
        _http = new(AggregationConfig.ListenEndpoint(config.HttpListen));
        _socks = new(AggregationConfig.ListenEndpoint(config.Socks5Listen));
    }
    public bool IsListening => _loops.Length == 2 && _loops.All(t => !t.IsCompleted);
    public void Start()
    {
        try {
            _http.Start(128); _socks.Start(128);
            _loops = [AcceptAsync(_http, false), AcceptAsync(_socks, true)];
        } catch { _http.Stop(); _socks.Stop(); throw; }
    }
    private async Task AcceptAsync(TcpListener listener, bool socks)
    {
        try {
            while (!_stop.IsCancellationRequested) {
                var client = await listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                if (_clients.Count >= 1024) { client.Dispose(); continue; }
                var id = Interlocked.Increment(ref _id); _clients[id] = client;
                var task = HandleAsync(client, socks); _sessions[id] = task;
                _ = task.ContinueWith(done => {
                    _ = done.Exception; // Observe per-client faults without logging target data.
                    _sessions.TryRemove(id, out var ignored); _clients.TryRemove(id, out var removed); client.Dispose();
                }, TaskScheduler.Default);
            }
        } catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
    }
    private async Task HandleAsync(TcpClient client, bool socks)
    {
        try {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(15));
            var stream = client.GetStream();
            if (socks) await SocksAsync(stream, handshake.Token).ConfigureAwait(false);
            else await HttpAsync(stream, handshake.Token).ConfigureAwait(false);
        } catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ArgumentException or ObjectDisposedException
            or HttpRequestException or System.Text.Json.JsonException or FormatException or InvalidOperationException) {
            // No target URLs, headers, payload or browser history in logs.
        }
    }
    private async Task HttpAsync(NetworkStream client, CancellationToken handshake)
    {
        var (headerBytes, leftover) = await ReadHttpHeaderAsync(client, handshake).ConfigureAwait(false);
        if (headerBytes is null) { await SendText(client, "HTTP/1.1 431 Request Header Fields Too Large\r\nConnection: close\r\nContent-Length: 0\r\n\r\n", handshake); return; }
        Stream clientStream = leftover.Length > 0 ? new PrefixedReadStream(client, leftover) : client;
        var lines = Encoding.Latin1.GetString(headerBytes).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || first[2] is not ("HTTP/1.1" or "HTTP/1.0") || !first[0].All(char.IsAsciiLetter)) throw new IOException("HTTP请求行无效");
        var headers = new List<(string Name, string Value)>();
        foreach (var line in lines.Skip(1).Where(l => l.Length > 0)) {
            var colon = line.IndexOf(':');
            if (colon < 1 || line[0] is ' ' or '\t' || !line[..colon].All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c))) throw new IOException("HTTP头无效");
            if (line.Any(c => c < 32 && c != '\t' || c == 127)) throw new IOException("HTTP头含控制字符");
            headers.Add((line[..colon], line[(colon + 1)..].Trim()));
        }
        var lengths = headers.Where(h => h.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).ToArray();
        var transfers = headers.Where(h => h.Name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (lengths.Length > 1 || transfers.Length > 1 || lengths.Length > 0 && transfers.Length > 0
            || lengths.Any(h => !long.TryParse(h.Value, out var n) || n < 0)
            || transfers.Any(h => !h.Value.Equals("chunked", StringComparison.OrdinalIgnoreCase))) throw new IOException("HTTP消息边界无效");
        if (first[0] == "CONNECT") {
            var portSeparator = first[1].LastIndexOf(':');
            if (portSeparator < 1 || !int.TryParse(first[1][(portSeparator + 1)..], out var explicitPort) || explicitPort is < 1 or > 65535)
                throw new IOException("CONNECT必须显式指定目标端口");
            if (!Uri.TryCreate("http://" + first[1], UriKind.Absolute, out var target) || target.UserInfo.Length != 0
                || target.AbsolutePath != "/" || target.Query.Length != 0 || target.Fragment.Length != 0) throw new IOException("CONNECT目标无效");
            await using var upstream = await OpenOrHttpError(client, target.Host, target.Port, handshake).ConfigureAwait(false);
            if (upstream is null) return;
            await SendText(client, "HTTP/1.1 200 Connection Established\r\n\r\n", handshake).ConfigureAwait(false);
            await RelayAsync(clientStream, upstream, _stop.Token).ConfigureAwait(false);
        } else {
            if (!Uri.TryCreate(first[1], UriKind.Absolute, out var target) || target.Scheme != "http" || target.UserInfo.Length != 0
                || target.Fragment.Length > 0) throw new IOException("仅支持绝对HTTP地址，HTTPS请使用CONNECT");
            if (headers.Any(h => h.Name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase))) throw new IOException("升级协议请使用CONNECT");
            var connectionHeaders = headers.Where(h => h.Name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                .SelectMany(h => h.Value.Split(',')).Select(h => h.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (connectionHeaders.Contains("Content-Length") || connectionHeaders.Contains("Transfer-Encoding") || connectionHeaders.Contains("Host")) throw new IOException("HTTP连接头无效");
            await using var upstream = await OpenOrHttpError(client, target.Host, target.Port, handshake).ConfigureAwait(false);
            if (upstream is null) return;
            var request = new StringBuilder().Append(first[0]).Append(' ').Append(target.PathAndQuery).Append(' ').Append(first[2]).Append("\r\n");
            foreach (var header in headers) {
                if (connectionHeaders.Contains(header.Name) || header.Name.Equals("Host", StringComparison.OrdinalIgnoreCase)
                    || header.Name.Equals("Connection", StringComparison.OrdinalIgnoreCase) || header.Name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
                    || header.Name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)) continue;
                request.Append(header.Name).Append(": ").Append(header.Value).Append("\r\n");
            }
            request.Append("Host: ").Append(target.Authority).Append("\r\nConnection: close\r\n\r\n");
            await SendText(upstream, request.ToString(), handshake).ConfigureAwait(false);
            await RelayHttpAsync(clientStream, upstream, lengths.Length == 1 ? long.Parse(lengths[0].Value, System.Globalization.CultureInfo.InvariantCulture) : 0,
                transfers.Length == 1, _stop.Token).ConfigureAwait(false);
        }
    }

    private static async Task<(byte[]? Header, byte[] Leftover)> ReadHttpHeaderAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[32768];
        int filled = 0;
        while (filled < buffer.Length) {
            int n = await stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), token).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            int searchStart = Math.Max(0, filled - 3);
            filled += n;
            var span = buffer.AsSpan(searchStart, filled - searchStart);
            int idx = span.IndexOf("\r\n\r\n"u8);
            if (idx >= 0) {
                int headerEnd = searchStart + idx + 4;
                var header = buffer.AsSpan(0, headerEnd).ToArray();
                var leftover = filled > headerEnd ? buffer.AsSpan(headerEnd, filled - headerEnd).ToArray() : [];
                return (header, leftover);
            }
        }
        return (null, []);
    }

    private sealed class PrefixedReadStream(Stream inner, byte[] prefix) : Stream
    {
        private int _offset;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) {
            if (_offset < prefix.Length) {
                int take = Math.Min(count, prefix.Length - _offset);
                Buffer.BlockCopy(prefix, _offset, buffer, offset, take);
                _offset += take;
                return take;
            }
            return inner.Read(buffer, offset, count);
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            if (_offset < prefix.Length) {
                int take = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.AsMemory(_offset, take).CopyTo(buffer);
                _offset += take;
                return ValueTask.FromResult(take);
            }
            return inner.ReadAsync(buffer, cancellationToken);
        }
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
    private async Task<Stream?> OpenOrHttpError(Stream client, string host, int port, CancellationToken token)
    {
        try { return await _pool.ConnectAsync(host, port, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or SocketException) {
            await SendText(client, "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n", token).ConfigureAwait(false); return null;
        }
    }
    private async Task SocksAsync(NetworkStream client, CancellationToken token)
    {
        var head = new byte[2]; await client.ReadExactlyAsync(head, token).ConfigureAwait(false);
        if (head[0] != 5 || head[1] == 0) throw new IOException("SOCKS版本无效");
        var methods = new byte[head[1]]; await client.ReadExactlyAsync(methods, token).ConfigureAwait(false);
        if (!methods.Contains((byte)0)) { await client.WriteAsync(new byte[] { 5, 255 }, token); return; }
        await client.WriteAsync(new byte[] { 5, 0 }, token).ConfigureAwait(false);
        var request = new byte[4]; await client.ReadExactlyAsync(request, token).ConfigureAwait(false);
        if (request[0] != 5 || request[2] != 0) throw new IOException("SOCKS请求无效");
        if (request[1] != 1) { await SocksReply(client, 7, token); return; } // BIND/UDP explicitly unsupported in v1.
        string host;
        if (request[3] == 1) { var ip = new byte[4]; await client.ReadExactlyAsync(ip, token); host = new IPAddress(ip).ToString(); }
        else if (request[3] == 3) {
            var len = new byte[1]; await client.ReadExactlyAsync(len, token); if (len[0] == 0) throw new IOException("空主机名");
            var name = new byte[len[0]]; await client.ReadExactlyAsync(name, token); host = Encoding.ASCII.GetString(name);
        } else { await SocksReply(client, 8, token); return; }
        var portBytes = new byte[2]; await client.ReadExactlyAsync(portBytes, token);
        int port = (portBytes[0] << 8) | portBytes[1];
        Stream upstream;
        try { upstream = await _pool.ConnectAsync(host, port, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or SocketException) { await SocksReply(client, 5, token); return; }
        await using (upstream.ConfigureAwait(false)) {
            await SocksReply(client, 0, token).ConfigureAwait(false);
            await RelayAsync(client, upstream, _stop.Token).ConfigureAwait(false);
        }
    }
    private static Task SocksReply(Stream stream, byte status, CancellationToken token)
        => stream.WriteAsync(new byte[] { 5, status, 0, 1, 0, 0, 0, 0, 0, 0 }, token).AsTask();
    private static Task SendText(Stream stream, string text, CancellationToken token)
        => stream.WriteAsync(Encoding.Latin1.GetBytes(text), token).AsTask();
    private static async Task RelayAsync(Stream client, Stream upstream, CancellationToken token)
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var up = client.CopyToAsync(upstream, cancelled.Token); var down = upstream.CopyToAsync(client, cancelled.Token);
        try {
            var first = await Task.WhenAny(up, down).ConfigureAwait(false);
            if (first == up && up.IsCompletedSuccessfully) {
                try { if (upstream is IHalfCloseStream half) half.ShutdownSend(); else if (upstream is NetworkStream network) network.Socket.Shutdown(SocketShutdown.Send); }
                catch (SocketException) { }
                // Preserve a response sent after the client half-closes its request.
                await down.ConfigureAwait(false);
            }
        } finally {
            cancelled.Cancel();
            try { await Task.WhenAll(up, down).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        }
    }
    private static async Task RelayHttpAsync(Stream client, Stream upstream, long length, bool chunked, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task Upload() {
            if (chunked) {
                while (true) {
                    var line = await LineAsync(client, stop.Token).ConfigureAwait(false);
                    var sizeText = line.Split(';')[0];
                    if (!long.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var size) || size < 0)
                        throw new IOException("chunk大小无效");
                    await SendText(upstream, line + "\r\n", stop.Token).ConfigureAwait(false);
                    if (size == 0) {
                        var trailers = 0;
                        do { line = await LineAsync(client, stop.Token).ConfigureAwait(false); trailers += line.Length + 2;
                            if (trailers > 32768) throw new IOException("尾部头过大");
                            await SendText(upstream, line + "\r\n", stop.Token).ConfigureAwait(false);
                        } while (line.Length > 0);
                        break;
                    }
                    await CopyExactlyAsync(client, upstream, size, stop.Token).ConfigureAwait(false);
                    if (await LineAsync(client, stop.Token).ConfigureAwait(false) != "") throw new IOException("chunk分隔无效");
                    await SendText(upstream, "\r\n", stop.Token).ConfigureAwait(false);
                }
            } else await CopyExactlyAsync(client, upstream, length, stop.Token).ConfigureAwait(false);
        }
        var upload = Upload(); var download = upstream.CopyToAsync(client, stop.Token);
        try {
            var first = await Task.WhenAny(upload, download).ConfigureAwait(false);
            if (first == upload) { await upload.ConfigureAwait(false); await download.ConfigureAwait(false); }
            else await download.ConfigureAwait(false);
        } finally {
            stop.Cancel();
            try { await Task.WhenAll(upload, download).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
    private static async Task CopyExactlyAsync(Stream input, Stream output, long count, CancellationToken token)
    {
        var buffer = new byte[32768];
        while (count > 0) {
            int n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), token).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false); count -= n;
        }
    }
    private static async Task<string> LineAsync(Stream stream, CancellationToken token)
    {
        var line = new List<byte>(); var one = new byte[1];
        while (line.Count < 8192) {
            await stream.ReadExactlyAsync(one, token).ConfigureAwait(false); line.Add(one[0]);
            if (line.Count >= 2 && line[^2] == 13 && line[^1] == 10) return Encoding.Latin1.GetString(line.ToArray()[..^2]);
        }
        throw new IOException("行过长");
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false); _http.Stop(); _socks.Stop();
        foreach (var client in _clients.Values) client.Dispose();
        try { await Task.WhenAll(_loops.Concat(_sessions.Values)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        _stop.Dispose();
    }
}
