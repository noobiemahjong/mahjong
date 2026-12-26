using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Network;

/// <summary>
/// WebSocket 连接：每条二进制消息恰好承载一整帧 <c>[u32 length][u8 type][payload]</c>。
/// 只做 I/O 与帧边界校验，不解释 payload、不读时钟；并发读/写各至多一个任务。
/// </summary>
public sealed class WebSocketConnection : IConnection
{
    private readonly WebSocket _socket;
    private readonly EndPoint _remoteEndPoint;
    private readonly TaskCompletionSource _closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _closed;

    /// <summary>接管一条已建立的 <see cref="WebSocket"/>；所有权转给本实例。</summary>
    /// <param name="socket">已连接的 WebSocket。</param>
    /// <param name="remoteEndPoint">对端端点，关闭后仍可读。</param>
    /// <exception cref="ArgumentNullException"><paramref name="socket"/> 或 <paramref name="remoteEndPoint"/> 为 null。</exception>
    public WebSocketConnection(WebSocket socket, EndPoint remoteEndPoint)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        _socket = socket;
        _remoteEndPoint = remoteEndPoint;
    }

    /// <summary>对端端点。</summary>
    public EndPoint RemoteEndPoint => _remoteEndPoint;

    /// <summary>连接是否仍可读写。</summary>
    public bool IsOpen => Volatile.Read(ref _closed) == 0;

    /// <summary>在 <see cref="Close"/> 被调用后完成的任务，供服务端 HTTP 请求处理保持连接存活。</summary>
    public Task ClosedTask => _closedTcs.Task;

    /// <summary>
    /// 读取一条完整的二进制 WebSocket 消息到 <paramref name="destination"/> 并校验帧长度前缀与总长一致。
    /// </summary>
    /// <param name="destination">接收缓冲，至少 <c>4 + FrameCodec.MaxFrameBytes</c>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>读取结果。</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 小于 5 字节。</exception>
    /// <exception cref="ObjectDisposedException">连接已关闭。</exception>
    public async ValueTask<FrameReadStatus> ReadFrameAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        if (destination.Length < FrameCodec.HeaderBytes)
        {
            throw new ArgumentException($"接收缓冲至少需要 {FrameCodec.HeaderBytes} 字节。", nameof(destination));
        }

        int total = 0;
        try
        {
            while (true)
            {
                ValueWebSocketReceiveResult result = await _socket
                    .ReceiveAsync(destination[total..], cancellationToken)
                    .ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return FrameReadStatus.Closed;
                }

                if (result.MessageType != WebSocketMessageType.Binary)
                {
                    return FrameReadStatus.Malformed;
                }

                total += result.Count;
                if (result.EndOfMessage)
                {
                    break;
                }

                if (total == destination.Length)
                {
                    return FrameReadStatus.Malformed;
                }
            }
        }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
        {
            return total == 0 ? FrameReadStatus.Closed : FrameReadStatus.Malformed;
        }

        if (total < FrameCodec.HeaderBytes)
        {
            return FrameReadStatus.Malformed;
        }

        uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(destination.Span);
        if (declaredLength < 1 || declaredLength > FrameCodec.MaxFrameBytes)
        {
            return FrameReadStatus.Malformed;
        }

        return total != FrameCodec.LengthPrefixBytes + (int)declaredLength
            ? FrameReadStatus.Malformed
            : FrameReadStatus.Frame;
    }

    /// <summary>将一整帧作为单条二进制 WebSocket 消息发送。</summary>
    /// <param name="frame">整帧字节。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="ObjectDisposedException">连接已关闭。</exception>
    public async ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        await _socket
            .SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 完成 WebSocket 优雅关闭握手（确保已排队的二进制消息先被对端读取），再中止并释放套接字。
    /// 仅供异步路由拒绝等非泵线程调用，内置 1 秒上限防止对端不回 Close 帧。
    /// </summary>
    /// <param name="reason">关闭原因。</param>
    /// <param name="cancellationToken">外部取消令牌。</param>
    public async ValueTask CloseGracefullyAsync(string reason, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                closeCts.CancelAfter(TimeSpan.FromSeconds(1));
                await _socket
                    .CloseAsync(WebSocketCloseStatus.NormalClosure, reason, closeCts.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // 对端提前断开或超时时直接落到 Abort/Dispose 清理。
        }
        finally
        {
            Close(reason);
        }
    }

    /// <summary>立即中止并释放 WebSocket（不阻塞等待关闭握手，可安全从单泵线程调用）；可重复调用。</summary>
    /// <param name="reason">关闭原因，仅用于宿主日志。</param>
    public void Close(string reason)
    {
        _ = reason;
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        try
        {
            _socket.Abort();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        _closedTcs.TrySetResult();
    }

    /// <summary>关闭连接；与 <see cref="Close"/> 等价。</summary>
    public ValueTask DisposeAsync()
    {
        Close("disposed");
        return ValueTask.CompletedTask;
    }
}

/// <summary>客户端 WebSocket 建连辅助（兼容 <c>ws://</c> 与 <c>wss://</c>，保留主机名用于 TLS SNI）。</summary>
public static class WebSocketClientTransport
{
    /// <summary>默认 WebSocket 协议层 KeepAlive 间隔。</summary>
    public static readonly TimeSpan DefaultKeepAliveInterval = TimeSpan.FromSeconds(20);

    /// <summary>连接到目标 <c>ws://</c> 或 <c>wss://</c> 地址并返回未握手的连接。</summary>
    /// <param name="uri">目标 WebSocket URI。</param>
    /// <param name="timeout">建连超时，必须为正。</param>
    /// <param name="cancellationToken">外部取消令牌。</param>
    /// <returns>已建立但尚未握手的 <see cref="WebSocketConnection"/>。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="uri"/> 为 null。</exception>
    /// <exception cref="ArgumentException"><paramref name="uri"/> 不是绝对 <c>ws://</c> 或 <c>wss://</c> URI。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> 不为正。</exception>
    /// <exception cref="TimeoutException">超过 <paramref name="timeout"/> 未连上。</exception>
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

        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = DefaultKeepAliveInterval;
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await socket.ConnectAsync(uri, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw new TimeoutException($"连接 {uri} 超过 {timeout.TotalSeconds:0.###} 秒。");
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return new WebSocketConnection(socket, new DnsEndPoint(uri.Host, uri.Port));
    }
}
