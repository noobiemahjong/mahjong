using System.Net;
using System.Net.Sockets;
using Godot;
using Mahjong.Session.Network;

namespace Mahjong.Client.Network;

/// <summary>
/// 基于 Godot <see cref="StreamPeerTcp"/> / <see cref="StreamPeerTls"/>（mbedTLS）与纯托管
/// <see cref="Rfc6455ClientWebSocketConnection"/> 的 WebSocket 连接工厂。
/// 绕开 Android（<c>linux-bionic-arm64</c>）上所有 OpenSSL 加密桥（<c>HttpClient</c>/<c>ClientWebSocket</c>/
/// <c>RandomNumberGenerator</c>），并精确发送单个 <c>Host:</c> 请求头以兼容 Cloudflare。
/// </summary>
public static class GodotWebSocketConnection
{
    private const int ConnectPollDelayMs = 5;
    private const int ReadPollDelayMs = 2;

    /// <summary>建立 <c>ws://</c> 或 <c>wss://</c> 连接并返回纯托管 <see cref="Rfc6455ClientWebSocketConnection"/>。</summary>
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

            Rfc6455ClientWebSocketConnection connection = await Rfc6455ClientWebSocketConnection
                .UpgradeAsync(peerStream, uri.PathAndQuery, hostHeader, new DnsEndPoint(uri.Host, port), deadline.Token)
                .ConfigureAwait(false);
            peerStream = null;
            return connection;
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

    /// <summary>
    /// 将 Godot <see cref="StreamPeerTcp"/> / <see cref="StreamPeerTls"/> 包装为线程安全的 .NET <see cref="Stream"/>，
    /// 供纯托管 <see cref="Rfc6455ClientWebSocketConnection"/> 读写。
    /// </summary>
    private sealed class GodotStreamPeerStream : Stream
    {
        private readonly object _gate = new();
        private readonly StreamPeerTcp _tcp;
        private readonly StreamPeerTls? _tls;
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
    /// 优先解析为 IPv4 字面量，规避 Godot 流在 Android 劣质 IPv6 路由下卡死的问题；
    /// 无 IPv4 记录或解析失败时回退原主机名以兼容纯 IPv6 网络。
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
