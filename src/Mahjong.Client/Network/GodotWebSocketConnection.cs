using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Godot;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network;

namespace Mahjong.Client.Network;

/// <summary>
/// 基于 Godot 内置 mbedTLS 的 WebSocket 连接实现：每条二进制消息恰好承载一整帧
/// <c>[u32 length][u8 type][payload]</c>。在 Android（<c>linux-bionic-arm64</c> NativeAOT）上
/// 绕开 .NET 的 OpenSSL 互操作，避免与系统 BoringSSL 冲突导致原生崩溃。
/// 所有 <see cref="WebSocketPeer"/> 调用经 <c>_gate</c> 串行化以保证跨线程安全。
/// </summary>
public sealed class GodotWebSocketConnection : IConnection
{
    private const int BufferSizeBytes = 256 * 1024;
    private const int MaxQueuedPackets = 4096;
    private const double HeartbeatIntervalSeconds = 20.0;
    private const int ConnectPollDelayMs = 5;
    private const int ReadPollDelayMs = 2;

    private readonly object _gate = new();
    private readonly WebSocketPeer _peer;
    private readonly EndPoint _remoteEndPoint;
    private int _closed;

    private GodotWebSocketConnection(WebSocketPeer peer, EndPoint remoteEndPoint)
    {
        _peer = peer;
        _remoteEndPoint = remoteEndPoint;
    }

    /// <summary>对端端点。</summary>
    public EndPoint RemoteEndPoint => _remoteEndPoint;

    /// <summary>连接是否仍可读写。</summary>
    public bool IsOpen => Volatile.Read(ref _closed) == 0;

    /// <summary>通过 <see cref="WebSocketPeer"/> 建立 <c>ws://</c> 或 <c>wss://</c> 连接。</summary>
    /// <param name="uri">目标 WebSocket URI。</param>
    /// <param name="timeout">建连超时，必须为正。</param>
    /// <param name="cancellationToken">外部取消令牌。</param>
    /// <returns>已建立但尚未握手的连接。</returns>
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

        var peer = new WebSocketPeer();
        peer.SetInboundBufferSize(BufferSizeBytes);
        peer.SetOutboundBufferSize(BufferSizeBytes);
        peer.SetMaxQueuedPackets(MaxQueuedPackets);
        peer.SetHeartbeatInterval(HeartbeatIntervalSeconds);
        peer.SetNoDelay(true);

        bool isWss = string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using TlsOptions? tls = isWss ? TlsOptions.Client(null, uri.Host) : null;
        try
        {
            string connectHost = await ClientWebSocketConnector
                .ResolveIpv4OrOriginalAsync(uri.Host, deadline.Token)
                .ConfigureAwait(false);
            string connectUrl = uri.AbsoluteUri;
            if (!string.Equals(connectHost, uri.Host, StringComparison.OrdinalIgnoreCase))
            {
                string hostHeader = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
                peer.SetHandshakeHeaders([$"Host: {hostHeader}"]);
                connectUrl = new UriBuilder(uri) { Host = connectHost }.Uri.AbsoluteUri;
            }

            Error startError = peer.ConnectToUrl(connectUrl, tls);
            if (startError != Error.Ok)
            {
                throw new IOException($"WebSocketPeer.ConnectToUrl 失败：{startError}");
            }

            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                peer.Poll();
                WebSocketPeer.State state = peer.GetReadyState();
                if (state == WebSocketPeer.State.Open)
                {
                    return new GodotWebSocketConnection(peer, new DnsEndPoint(uri.Host, uri.Port));
                }

                if (state is WebSocketPeer.State.Closing or WebSocketPeer.State.Closed)
                {
                    int closeCode = peer.GetCloseCode();
                    string closeReason = peer.GetCloseReason();
                    throw new IOException($"WebSocket 连接被关闭（code={closeCode}, reason={closeReason}）。");
                }

                await Task.Delay(ConnectPollDelayMs, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            peer.Close(1000, "timeout");
            peer.Dispose();
            throw new TimeoutException($"连接 {uri} 超过 {timeout.TotalSeconds:0.###} 秒。");
        }
        catch
        {
            peer.Close(1000, "connect-failed");
            peer.Dispose();
            throw;
        }
    }

    /// <summary>轮询读取一条完整二进制消息到 <paramref name="destination"/> 并校验帧长度前缀。</summary>
    public async ValueTask<FrameReadStatus> ReadFrameAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        if (destination.Length < FrameCodec.HeaderBytes)
        {
            throw new ArgumentException($"接收缓冲至少需要 {FrameCodec.HeaderBytes} 字节。", nameof(destination));
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (Volatile.Read(ref _closed) != 0)
                {
                    return FrameReadStatus.Closed;
                }

                _peer.Poll();
                if (_peer.GetAvailablePacketCount() > 0)
                {
                    if (_peer.WasStringPacket())
                    {
                        _ = _peer.GetPacket();
                        return FrameReadStatus.Malformed;
                    }

                    byte[] packet = _peer.GetPacket();
                    if (packet.Length < FrameCodec.HeaderBytes || packet.Length > destination.Length)
                    {
                        return FrameReadStatus.Malformed;
                    }

                    uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(packet);
                    if (declaredLength < 1
                        || declaredLength > FrameCodec.MaxFrameBytes
                        || packet.Length != FrameCodec.LengthPrefixBytes + (int)declaredLength)
                    {
                        return FrameReadStatus.Malformed;
                    }

                    packet.CopyTo(destination.Span);
                    return FrameReadStatus.Frame;
                }

                WebSocketPeer.State state = _peer.GetReadyState();
                if (state is WebSocketPeer.State.Closed or WebSocketPeer.State.Closing)
                {
                    return FrameReadStatus.Closed;
                }
            }

            await Task.Delay(ReadPollDelayMs, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>发送一整帧二进制消息。</summary>
    public ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            _peer.Poll();
            if (_peer.GetReadyState() != WebSocketPeer.State.Open)
            {
                throw new IOException("WebSocket 连接未处于打开状态。");
            }

            Error err = _peer.Send(frame.ToArray(), WebSocketPeer.WriteMode.Binary);
            if (err != Error.Ok)
            {
                throw new IOException($"WebSocketPeer.Send 失败：{err}");
            }

            _peer.Poll();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>关闭并释放底层 <see cref="WebSocketPeer"/>；可重复调用。</summary>
    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            _peer.Close(1000, reason);
            _peer.Dispose();
        }
    }

    /// <summary>关闭连接；与 <see cref="Close"/> 等价。</summary>
    public ValueTask DisposeAsync()
    {
        Close("disposed");
        return ValueTask.CompletedTask;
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
