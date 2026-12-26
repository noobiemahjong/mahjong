using System.Buffers.Binary;
using System.Net;
using System.Text;
using Mahjong.Core.Crypto;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Network;

/// <summary>
/// 纯托管 RFC 6455 客户端 WebSocket 连接：零 <c>System.Security.Cryptography</c>、零 <c>System.Net.WebSockets</c> 依赖。
/// <c>Sec-WebSocket-Key</c> 与 4 字节掩码全部取自 <see cref="EntropySource"/>，
/// 适用于 Android <c>linux-bionic-arm64</c> NativeAOT（避开 OpenSSL 加密桥 SIGABRT）并精确输出单个 <c>Host:</c> 请求头。
/// </summary>
public sealed class Rfc6455ClientWebSocketConnection : IConnection
{
    private const int MaxHandshakeHeaderBytes = 16 * 1024;
    private const int MaxControlPayloadBytes = 125;
    private const byte OpcodeContinuation = 0x00;
    private const byte OpcodeBinary = 0x02;
    private const byte OpcodeClose = 0x08;
    private const byte OpcodePing = 0x09;
    private const byte OpcodePong = 0x0A;

    private static readonly byte[] HeaderTerminator = "\r\n\r\n"u8.ToArray();

    private readonly Stream _stream;
    private readonly EndPoint _remoteEndPoint;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private byte[]? _prefetched;
    private int _prefetchedOffset;
    private int _closed;

    private Rfc6455ClientWebSocketConnection(
        Stream stream,
        EndPoint remoteEndPoint,
        byte[]? prefetched)
    {
        _stream = stream;
        _remoteEndPoint = remoteEndPoint;
        _prefetched = prefetched is { Length: > 0 } ? prefetched : null;
    }

    /// <summary>对端端点。</summary>
    public EndPoint RemoteEndPoint => _remoteEndPoint;

    /// <summary>连接是否仍可读写。</summary>
    public bool IsOpen => Volatile.Read(ref _closed) == 0;

    /// <summary>
    /// 在已建立的字节流上执行 RFC 6455 HTTP/1.1 101 升级握手（只发送单个 <c>Host:</c> 头），
    /// 并保留 <c>\r\n\r\n</c> 之后可能同包到达的尾随字节。
    /// </summary>
    /// <param name="stream">已建立的底层流；成功后所有权转移给返回连接。</param>
    /// <param name="pathAndQuery">请求路径与查询串（如 <c>/ws</c>）。</param>
    /// <param name="hostHeader">精确的 <c>Host</c> 请求头值（如 <c>play.example.com</c>）。</param>
    /// <param name="remoteEndPoint">对端端点。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>升级完成、尚未业务握手的连接。</returns>
    public static async Task<Rfc6455ClientWebSocketConnection> UpgradeAsync(
        Stream stream,
        string pathAndQuery,
        string hostHeader,
        EndPoint remoteEndPoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        string key = Convert.ToBase64String(EntropySource.GetBytes(16));
        string request =
            $"GET {pathAndQuery} HTTP/1.1\r\n" +
            $"Host: {hostHeader}\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Key: {key}\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n";

        byte[] requestBytes = Encoding.ASCII.GetBytes(request);
        await stream.WriteAsync(requestBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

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

        byte[]? extra = total > terminatorEnd
            ? headerBuffer.AsSpan(terminatorEnd, total - terminatorEnd).ToArray()
            : null;
        return new Rfc6455ClientWebSocketConnection(stream, remoteEndPoint, extra);
    }

    /// <summary>读取一条完整二进制消息（自动响应 Ping、跳过 Pong、支持分片）并校验帧长度前缀。</summary>
    public async ValueTask<FrameReadStatus> ReadFrameAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        if (destination.Length < FrameCodec.HeaderBytes)
        {
            throw new ArgumentException($"接收缓冲至少需要 {FrameCodec.HeaderBytes} 字节。", nameof(destination));
        }

        byte[] header = new byte[10];
        bool inMessage = false;
        int total = 0;

        while (true)
        {
            if (!await ReadExactAsync(header.AsMemory(0, 2), cancellationToken).ConfigureAwait(false))
            {
                return total == 0 && !inMessage ? FrameReadStatus.Closed : FrameReadStatus.Malformed;
            }

            byte b0 = header[0];
            byte b1 = header[1];
            bool fin = (b0 & 0x80) != 0;
            byte opcode = (byte)(b0 & 0x0F);
            bool masked = (b1 & 0x80) != 0;
            ulong payloadLen = (ulong)(b1 & 0x7F);

            if (payloadLen == 126)
            {
                if (!await ReadExactAsync(header.AsMemory(0, 2), cancellationToken).ConfigureAwait(false))
                {
                    return FrameReadStatus.Malformed;
                }

                payloadLen = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0, 2));
            }
            else if (payloadLen == 127)
            {
                if (!await ReadExactAsync(header.AsMemory(0, 8), cancellationToken).ConfigureAwait(false))
                {
                    return FrameReadStatus.Malformed;
                }

                payloadLen = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(0, 8));
                if ((payloadLen & (1UL << 63)) != 0)
                {
                    return FrameReadStatus.Malformed;
                }
            }

            byte[]? maskKey = null;
            if (masked)
            {
                maskKey = new byte[4];
                if (!await ReadExactAsync(maskKey, cancellationToken).ConfigureAwait(false))
                {
                    return FrameReadStatus.Malformed;
                }
            }

            // 控制帧可穿插在分片消息之间，但必须 FIN=1 且载荷 ≤125B。
            if (opcode >= 0x08)
            {
                if (!fin || payloadLen > MaxControlPayloadBytes)
                {
                    return FrameReadStatus.Malformed;
                }

                byte[] controlPayload = payloadLen == 0 ? [] : new byte[(int)payloadLen];
                if (controlPayload.Length > 0)
                {
                    if (!await ReadExactAsync(controlPayload, cancellationToken).ConfigureAwait(false))
                    {
                        return FrameReadStatus.Malformed;
                    }

                    if (maskKey is not null)
                    {
                        ApplyMask(controlPayload, maskKey);
                    }
                }

                if (opcode == OpcodeClose)
                {
                    return FrameReadStatus.Closed;
                }

                if (opcode == OpcodePing)
                {
                    await SendMaskedFrameAsync(OpcodePong, controlPayload, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (opcode == OpcodePong)
                {
                    continue;
                }

                return FrameReadStatus.Malformed;
            }

            if (!inMessage)
            {
                if (opcode != OpcodeBinary)
                {
                    return FrameReadStatus.Malformed;
                }

                inMessage = true;
            }
            else if (opcode != OpcodeContinuation)
            {
                return FrameReadStatus.Malformed;
            }

            if (payloadLen > (ulong)(destination.Length - total))
            {
                return FrameReadStatus.Malformed;
            }

            int chunkLen = (int)payloadLen;
            if (chunkLen > 0)
            {
                Memory<byte> slice = destination.Slice(total, chunkLen);
                if (!await ReadExactAsync(slice, cancellationToken).ConfigureAwait(false))
                {
                    return FrameReadStatus.Malformed;
                }

                if (maskKey is not null)
                {
                    ApplyMask(slice.Span, maskKey);
                }

                total += chunkLen;
            }

            if (fin)
            {
                break;
            }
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

    /// <summary>将一整帧作为掩码后的单条 RFC 6455 Binary 消息发送。</summary>
    public ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        return new ValueTask(SendMaskedFrameAsync(OpcodeBinary, frame, cancellationToken));
    }

    /// <summary>立即关闭并释放底层流（不阻塞等待关闭握手）；可重复调用。</summary>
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
        }
    }

    /// <summary>关闭连接；与 <see cref="Close"/> 等价。</summary>
    public ValueTask DisposeAsync()
    {
        Close("disposed");
        return ValueTask.CompletedTask;
    }

    private async Task SendMaskedFrameAsync(byte opcode, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        int len = payload.Length;
        int headerLen = len <= 125 ? 2 : len <= ushort.MaxValue ? 4 : 10;
        byte[] packet = new byte[headerLen + 4 + len];

        packet[0] = (byte)(0x80 | (opcode & 0x0F));
        if (len <= 125)
        {
            packet[1] = (byte)(0x80 | len);
        }
        else if (len <= ushort.MaxValue)
        {
            packet[1] = 0x80 | 126;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)len);
        }
        else
        {
            packet[1] = 0x80 | 127;
            BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(2, 8), (ulong)len);
        }

        Span<byte> mask = packet.AsSpan(headerLen, 4);
        EntropySource.Fill(mask);
        Span<byte> body = packet.AsSpan(headerLen + 4, len);
        payload.Span.CopyTo(body);
        ApplyMask(body, mask);

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                throw new ObjectDisposedException(nameof(Rfc6455ClientWebSocketConnection));
            }

            await _stream.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async ValueTask<bool> ReadExactAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        int offset = 0;
        if (_prefetched is { } prefetched)
        {
            int remaining = prefetched.Length - _prefetchedOffset;
            int toCopy = Math.Min(remaining, destination.Length);
            prefetched.AsSpan(_prefetchedOffset, toCopy).CopyTo(destination.Span);
            _prefetchedOffset += toCopy;
            offset += toCopy;
            if (_prefetchedOffset >= prefetched.Length)
            {
                _prefetched = null;
                _prefetchedOffset = 0;
            }
        }

        while (offset < destination.Length)
        {
            int read = await _stream.ReadAsync(destination[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    private static void ApplyMask(Span<byte> data, ReadOnlySpan<byte> mask)
    {
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= mask[i & 3];
        }
    }
}
