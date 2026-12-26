using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Godot;
using Mahjong.Session.Network;

namespace Mahjong.Client.Network;

/// <summary>
/// 基于 Godot <see cref="StreamPeerTcp"/> / <see cref="StreamPeerTls"/>（mbedTLS）与托管
/// <see cref="WebSocket.CreateFromStream"/> 的 WebSocket 连接工厂。
/// 绕开 Android（<c>linux-bionic-arm64</c>）上 .NET OpenSSL 崩溃，同时避免 <c>WebSocketPeer</c>
/// 在连接 IPv4 字面量时产生重复 <c>Host:</c> 请求头而被 Cloudflare 拒绝。
/// </summary>
public static class GodotWebSocketConnection
{
    private const int ConnectPollDelayMs = 5;
    private const int ReadPollDelayMs = 2;
    private const int MaxHandshakeHeaderBytes = 16 * 1024;
    private static readonly byte[] HeaderTerminator = "\r\n\r\n"u8.ToArray();

    /// <summary>建立 <c>ws://</c> 或 <c>wss://</c> 连接并返回托管 <see cref="WebSocketConnection"/>。</summary>
    /// <param name="uri">目标 WebSocket URI。</param>
    /// <param name="timeout">建连与握手总超时，必须为正。</param>
    /// <param name="cancellationToken">外部取消令牌。</param>
    /// <returns>已完成 HTTP 101 升级、尚未业务握手的连接。</returns>
    public static async ValueTask<IConnection> ConnectAsync(
        Uri uri,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri
            || (!string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"不支持的 WebSocket URI：{uri}", nameof(uri));
        }

        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "连接超时必须为正。");
        }

        bool isWss = string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase);
        int port = uri.IsDefaultPort ? (isWss ? 443 : 80) : uri.Port;
        string hostHeader = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        StreamPeerTcp? tcp = null;
        StreamPeerTls? tls = null;
        GodotStreamPeerStream? peerStream = null;
        try
        {
            string connectHost = await ClientWebSocketConnector
                .ResolveIpv4OrOriginalAsync(uri.Host, deadline.Token)
                .ConfigureAwait(false);

            tcp = new StreamPeerTcp();
            Error tcpErr = tcp.ConnectToHost(connectHost, port);
            if (tcpErr != Error.Ok)
            {
                throw new IOException($"StreamPeerTcp.ConnectToHost 失败：{tcpErr}");
            }

            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                tcp.Poll();
                StreamPeerSocket.Status status = tcp.GetStatus();
                if (status == StreamPeerSocket.Status.Connected)
                {
                    break;
                }

                if (status is StreamPeerSocket.Status.Error or StreamPeerSocket.Status.None)
                {
                    throw new IOException($"TCP 连接失败：{status}");
                }

                await Task.Delay(ConnectPollDelayMs, deadline.Token).ConfigureAwait(false);
            }

            tcp.SetNoDelay(true);

            if (isWss)
            {
                tls = new StreamPeerTls();
                using TlsOptions tlsOptions = TlsOptions.Client(null, uri.Host);
                Error tlsErr = tls.ConnectToStream(tcp, uri.Host, tlsOptions);
                if (tlsErr != Error.Ok)
                {
                    throw new IOException($"StreamPeerTls.ConnectToStream 失败：{tlsErr}");
                }

                while (true)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    tls.Poll();
                    StreamPeerTls.Status status = tls.GetStatus();
                    if (status == StreamPeerTls.Status.Connected)
                    {
                        break;
                    }

                    if (status is StreamPeerTls.Status.Error
                        or StreamPeerTls.Status.ErrorHostnameMismatch
                        or StreamPeerTls.Status.Disconnected)
                    {
                        throw new IOException($"TLS 握手失败：{status}");
                    }

                    await Task.Delay(ConnectPollDelayMs, deadline.Token).ConfigureAwait(false);
                }
            }

            peerStream = new GodotStreamPeerStream(tcp, tls);
            tcp = null;
            tls = null;

            await PerformUpgradeHandshakeAsync(peerStream, uri.PathAndQuery, hostHeader, deadline.Token)
                .ConfigureAwait(false);

            WebSocket socket = WebSocket.CreateFromStream(
                peerStream,
                new WebSocketCreationOptions
                {
                    IsServer = false,
                    KeepAliveInterval = WebSocketClientTransport.DefaultKeepAliveInterval,
                });
            peerStream = null;
            return new WebSocketConnection(socket, new DnsEndPoint(uri.Host, port));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            peerStream?.Dispose();
            tls?.DisconnectFromStream();
            tls?.Dispose();
            tcp?.DisconnectFromHost();
            tcp?.Dispose();
            throw new TimeoutException($"连接 {uri} 超过 {timeout.TotalSeconds:0.###} 秒。");
        }
        catch
        {
            peerStream?.Dispose();
            tls?.DisconnectFromStream();
            tls?.Dispose();
            tcp?.DisconnectFromHost();
            tcp?.Dispose();
            throw;
        }
    }

    private static async Task PerformUpgradeHandshakeAsync(
        GodotStreamPeerStream stream,
        string pathAndQuery,
        string hostHeader,
        CancellationToken cancellationToken)
    {
        string key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        string request =
            $"GET {pathAndQuery} HTTP/1.1\r\n" +
            $"Host: {hostHeader}\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Key: {key}\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n";

        byte[] requestBytes = Encoding.ASCII.GetBytes(request);
        await stream.WriteAsync(requestBytes, cancellationToken).ConfigureAwait(false);

        byte[] headerBuffer = new byte[MaxHandshakeHeaderBytes];
        int total = 0;
        int terminatorEnd = -1;
        while (terminatorEnd < 0)
        {
            if (total >= headerBuffer.Length)
            {
                throw new IOException("WebSocket 握手响应头超过长度上限。");
            }

            int read = await stream.ReadAsync(headerBuffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("WebSocket 握手期间连接被对端关闭。");
            }

            total += read;
            int idx = headerBuffer.AsSpan(0, total).IndexOf(HeaderTerminator);
            if (idx >= 0)
            {
                terminatorEnd = idx + HeaderTerminator.Length;
            }
        }

        string headersText = Encoding.ASCII.GetString(headerBuffer, 0, terminatorEnd);
        int lineEnd = headersText.IndexOf("\r\n", StringComparison.Ordinal);
        string statusLine = lineEnd >= 0 ? headersText[..lineEnd] : headersText;
        if (!statusLine.StartsWith("HTTP/1.1 101", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"WebSocket 握手失败：{statusLine}");
        }

        if (total > terminatorEnd)
        {
            stream.SetPrefetched(headerBuffer.AsSpan(terminatorEnd, total - terminatorEnd).ToArray());
        }
    }

    /// <summary>
    /// 将 Godot <see cref="StreamPeerTcp"/> / <see cref="StreamPeerTls"/> 包装为线程安全的 .NET <see cref="Stream"/>，
    /// 供托管 <see cref="WebSocket.CreateFromStream"/> 读写。
    /// </summary>
    private sealed class GodotStreamPeerStream : Stream
    {
        private readonly object _gate = new();
        private readonly StreamPeerTcp _tcp;
        private readonly StreamPeerTls? _tls;
        private byte[]? _prefetched;
        private int _prefetchedOffset;
        private int _disposed;

        public GodotStreamPeerStream(StreamPeerTcp tcp, StreamPeerTls? tls)
        {
            _tcp = tcp;
            _tls = tls;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void SetPrefetched(byte[] bytes)
        {
            if (bytes.Length == 0)
            {
                return;
            }

            _prefetched = bytes;
            _prefetchedOffset = 0;
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }

            if (_prefetched is { } prefetched)
            {
                int remaining = prefetched.Length - _prefetchedOffset;
                int toCopy = Math.Min(remaining, buffer.Length);
                prefetched.AsSpan(_prefetchedOffset, toCopy).CopyTo(buffer.Span);
                _prefetchedOffset += toCopy;
                if (_prefetchedOffset >= prefetched.Length)
                {
                    _prefetched = null;
                    _prefetchedOffset = 0;
                }

                return toCopy;
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return 0;
                    }

                    PollPeerLocked();
                    int available = GetAvailableBytesLocked();
                    if (available > 0)
                    {
                        int requestCount = Math.Min(available, buffer.Length);
                        Godot.Collections.Array result = GetPartialDataLocked(requestCount);
                        Error err = (Error)(int)result[0];
                        if (err != Error.Ok)
                        {
                            return 0;
                        }

                        byte[] data = result[1].AsByteArray();
                        if (data.Length > 0)
                        {
                            data.CopyTo(buffer.Span);
                            return data.Length;
                        }
                    }

                    if (!IsConnectedLocked())
                    {
                        return 0;
                    }
                }

                await Task.Delay(ReadPollDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.Length == 0)
            {
                return ValueTask.CompletedTask;
            }

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                PollPeerLocked();
                if (!IsConnectedLocked())
                {
                    throw new IOException("底层连接已断开。");
                }

                Error err = _tls is not null
                    ? _tls.PutData(buffer.Span)
                    : _tcp.PutData(buffer.Span);
                if (err != Error.Ok)
                {
                    throw new IOException($"StreamPeer.PutData 失败：{err}");
                }

                PollPeerLocked();
            }

            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                base.Dispose(disposing);
                return;
            }

            lock (_gate)
            {
                if (_tls is not null)
                {
                    _tls.DisconnectFromStream();
                    _tls.Dispose();
                }

                _tcp.DisconnectFromHost();
                _tcp.Dispose();
            }

            base.Dispose(disposing);
        }

        private void PollPeerLocked()
        {
            _tcp.Poll();
            _tls?.Poll();
        }

        private int GetAvailableBytesLocked() =>
            _tls is not null ? _tls.GetAvailableBytes() : _tcp.GetAvailableBytes();

        private Godot.Collections.Array GetPartialDataLocked(int count) =>
            _tls is not null ? _tls.GetPartialData(count) : _tcp.GetPartialData(count);

        private bool IsConnectedLocked() =>
            _tcp.GetStatus() == StreamPeerSocket.Status.Connected
            && (_tls is null || _tls.GetStatus() == StreamPeerTls.Status.Connected);
    }
}

/// <summary>按平台选择 WebSocket 建连后端：Android 走 Godot 内置 mbedTLS，桌面端走 .NET BCL。</summary>
public static class ClientWebSocketConnector
{
    /// <summary>
    /// 当前是否必须改用 Godot 内置 mbedTLS。在 <c>linux-bionic-arm64</c> 上
    /// <see cref="OperatingSystem.IsAndroid"/> 可能返回 false，因此同时检查 <c>OS.HasFeature("android")</c>。
    /// </summary>
    public static bool UseGodotTls => OperatingSystem.IsAndroid() || OS.HasFeature("android");

    /// <summary>建立 <c>ws://</c> 或 <c>wss://</c> 连接。</summary>
    public static ValueTask<IConnection> ConnectAsync(
        Uri uri,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        UseGodotTls
            ? GodotWebSocketConnection.ConnectAsync(uri, timeout, cancellationToken)
            : WebSocketClientTransport.ConnectAsync(uri, timeout, cancellationToken);

    /// <summary>
    /// 优先解析为 IPv4 字面量，规避 Godot <c>HttpClient</c>/<c>WebSocketPeer</c> 无 Happy Eyeballs
    /// 时在 Android 劣质 IPv6 路由下卡死的问题；无 IPv4 记录或解析失败时回退原主机名以兼容纯 IPv6 网络。
    /// </summary>
    internal static async Task<string> ResolveIpv4OrOriginalAsync(string host, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host) || IPAddress.TryParse(host, out _))
        {
            return host;
        }

        try
        {
            IPAddress[] addresses = await Dns
                .GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellationToken)
                .ConfigureAwait(false);
            return addresses.Length > 0 ? addresses[0].ToString() : host;
        }
        catch (SocketException)
        {
            return host;
        }
    }
}
