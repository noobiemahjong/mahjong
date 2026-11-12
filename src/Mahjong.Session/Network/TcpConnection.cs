using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Network;

/// <summary>
/// TCP 连接：按 <c>[u32 length][u8 type][payload]</c> 切帧，<see cref="ReadFrameAsync"/> 每次恰好读一整帧
/// （先 4 字节长度前缀，再 <c>length</c> 字节），因此交给 <see cref="FrameCodec.TryReadFrame"/> 的切片总能精确匹配。
/// 只做 I/O 与帧边界校验，不解释 payload、不读时钟；并发读/写各至多一个任务。
/// </summary>
public sealed class TcpConnection : IConnection
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly EndPoint _remoteEndPoint;
    private int _closed;

    /// <summary>接管一条已连接套接字；端点在这里取定，关闭后仍可读。</summary>
    /// <param name="client">已连接的客户端套接字；所有权转给本实例。</param>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> 为 null。</exception>
    internal TcpConnection(TcpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _client.NoDelay = true;
        _stream = client.GetStream();
        _remoteEndPoint = client.Client.RemoteEndPoint ?? new IPEndPoint(IPAddress.None, 0);
    }

    /// <summary>对端端点。</summary>
    public EndPoint RemoteEndPoint => _remoteEndPoint;

    /// <summary>连接是否仍可读写。</summary>
    public bool IsOpen => Volatile.Read(ref _closed) == 0;

    /// <summary>
    /// 读一整帧：前缀不足 4 字节或帧体不足 <c>length</c> 字节都算 <see cref="FrameReadStatus.Malformed"/>，
    /// 前缀前即 EOF 返回 <see cref="FrameReadStatus.Closed"/>（对端正常关闭）。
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

        int prefixBytes = await ReadToEndAsync(destination[..FrameCodec.LengthPrefixBytes], cancellationToken)
            .ConfigureAwait(false);
        if (prefixBytes == 0)
        {
            return FrameReadStatus.Closed;
        }

        if (prefixBytes < FrameCodec.LengthPrefixBytes)
        {
            return FrameReadStatus.Malformed;
        }

        uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(destination.Span);
        if (declaredLength < 1 || declaredLength > FrameCodec.MaxFrameBytes)
        {
            return FrameReadStatus.Malformed;
        }

        int frameLength = FrameCodec.LengthPrefixBytes + (int)declaredLength;
        if (destination.Length < frameLength)
        {
            // 契约要求目标缓冲至少 4 + MaxFrameBytes（见 IConnection.ReadFrameAsync）：对端长度在界内而
            // 缓冲装不下，是调用方缺陷而非对端坏帧；仍按 Malformed 终止连接，因为帧边界已不可信，
            // 让该连接退出比在错误缓冲上继续读更安全（ReadLoop 恒租 65540 字节，生产路径不触发）。
            return FrameReadStatus.Malformed;
        }

        int bodyBytes = await ReadToEndAsync(destination[FrameCodec.LengthPrefixBytes..frameLength], cancellationToken)
            .ConfigureAwait(false);
        return bodyBytes < (int)declaredLength ? FrameReadStatus.Malformed : FrameReadStatus.Frame;
    }

    /// <summary>发送一整帧；<see cref="NetworkStream"/> 的写入要么写满整块，要么抛异常。</summary>
    /// <param name="frame">整帧字节。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="ObjectDisposedException">连接已关闭。</exception>
    public async ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        await _stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>关闭连接并释放套接字；可重复调用。</summary>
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
            _stream.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // 对端先关闭时流已释放，无需处理。
        }

        _client.Dispose();
    }

    /// <summary>关闭连接；与 <see cref="Close"/> 等价。</summary>
    public ValueTask DisposeAsync()
    {
        Close("disposed");
        return ValueTask.CompletedTask;
    }

    /// <summary>读到缓冲填满或对端关闭；返回实际字节数。</summary>
    private async ValueTask<int> ReadToEndAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await _stream.ReadAsync(buffer[total..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
