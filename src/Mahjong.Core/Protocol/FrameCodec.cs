using System.Buffers.Binary;

namespace Mahjong.Core.Protocol;

/// <summary>
/// 帧外壳编解码：<c>[u32 length][u8 type][payload]</c>，小端，<c>length = 1 + payload</c>。
/// 只做布局与越界判定，不解释 payload；短读、尾随字节、长度越界与未知 type 一律返回 false。
/// </summary>
public static class FrameCodec
{
    /// <summary>长度字段允许的最大值（含 type 字节），即 protocol §1 的 64KB。</summary>
    public const int MaxFrameBytes = 64 * 1024;

    /// <summary>长度前缀占用字节数。</summary>
    public const int LengthPrefixBytes = 4;

    /// <summary>长度前缀加 type 的固定头长；整帧字节数 = <see cref="HeaderBytes"/> + payload 长度。</summary>
    public const int HeaderBytes = LengthPrefixBytes + 1;

    /// <summary>单帧 payload 上限：<see cref="MaxFrameBytes"/> 减去 type 字节。</summary>
    public const int MaxPayloadBytes = MaxFrameBytes - 1;

    private const int CommandPayloadBytes = 21;

    private const int AckPayloadBytes = 8;

    /// <summary>
    /// 从一帧的完整字节里取出 type 与 payload。<paramref name="source"/> 必须以长度前缀开头，且总长度等于
    /// <c>4 + length</c>：短读、尾随字节、<c>length &lt; 1</c>、超过 <see cref="MaxFrameBytes"/> 与未知 type 都返回 false。
    /// </summary>
    /// <param name="source">收到的字节，从长度前缀开始。</param>
    /// <param name="type">成功时为帧类型；失败时为 0。</param>
    /// <param name="payload">成功时为 <paramref name="source"/> 的 payload 切片，不复制；失败时为空。</param>
    /// <returns>布局合法返回 true。</returns>
    public static bool TryReadFrame(ReadOnlySpan<byte> source, out byte type, out ReadOnlySpan<byte> payload)
    {
        type = 0;
        payload = default;
        if (source.Length < HeaderBytes)
        {
            return false;
        }

        uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(source);
        if (declaredLength < 1 || declaredLength > MaxFrameBytes)
        {
            return false;
        }

        if (source.Length != LengthPrefixBytes + (int)declaredLength)
        {
            return false;
        }

        byte frameType = source[LengthPrefixBytes];
        if (!FrameTypes.IsKnown(frameType))
        {
            return false;
        }

        type = frameType;
        payload = source.Slice(HeaderBytes, (int)declaredLength - 1);
        return true;
    }

    /// <summary>
    /// 写出一帧（长度前缀 + type + payload）。
    /// </summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <param name="type">帧类型；未知 type 抛 <see cref="ArgumentOutOfRangeException"/>。</param>
    /// <param name="payload">payload，可空；超过 <see cref="MaxPayloadBytes"/> 抛 <see cref="ArgumentOutOfRangeException"/>。</param>
    /// <returns>写出的整帧字节数。</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 不足以容纳整帧。</exception>
    public static int WriteFrame(Span<byte> destination, byte type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length, "payload 超过 64KB 帧上限。");
        }

        int offset = WriteHeader(destination, type, payload.Length);
        payload.CopyTo(destination[offset..]);
        return offset + payload.Length;
    }

    /// <summary>
    /// 解析 Command 的 payload；长度必须恰好 21 字节。verb 与 <c>requestId</c>/<c>clientSeq</c> 的取值不在 codec 校验：
    /// 负值按 protocol §3 由宿主归入坏帧断开，codec 原样带出以便判定。
    /// </summary>
    /// <param name="payload">帧 payload。</param>
    /// <param name="command">成功时为解码结果。</param>
    /// <returns>长度合法返回 true。</returns>
    public static bool TryParseCommand(ReadOnlySpan<byte> payload, out CommandMessage command)
    {
        if (payload.Length != CommandPayloadBytes)
        {
            command = default;
            return false;
        }

        command = new CommandMessage(
            BinaryPrimitives.ReadInt64LittleEndian(payload),
            BinaryPrimitives.ReadInt64LittleEndian(payload[8..]),
            payload[16],
            BinaryPrimitives.ReadUInt16LittleEndian(payload[17..]),
            BinaryPrimitives.ReadUInt16LittleEndian(payload[19..]));
        return true;
    }

    /// <summary>解析 Ack 的 payload（<c>lastAppliedSeq i64</c>）；长度必须恰好 8 字节，范围判定归宿主。</summary>
    /// <param name="payload">帧 payload。</param>
    /// <param name="ack">成功时为 <c>lastAppliedSeq</c>。</param>
    /// <returns>长度合法返回 true。</returns>
    public static bool TryParseAck(ReadOnlySpan<byte> payload, out long ack)
    {
        if (payload.Length != AckPayloadBytes)
        {
            ack = 0;
            return false;
        }

        ack = BinaryPrimitives.ReadInt64LittleEndian(payload);
        return true;
    }

    /// <summary>Ping 无 payload：空 payload 才算合法。</summary>
    /// <param name="payload">帧 payload。</param>
    /// <returns>payload 为空返回 true。</returns>
    public static bool TryParsePing(ReadOnlySpan<byte> payload) => payload.IsEmpty;

    /// <summary>写出完整 Command 帧（payload 21 字节），与 <see cref="TryParseCommand"/> 互逆。</summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <param name="command">Command 字段；取值原样写出，codec 不校验 verb 与符号。</param>
    /// <returns>写出的整帧字节数（26）。</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 不足 26 字节。</exception>
    public static int WriteCommand(Span<byte> destination, in CommandMessage command)
    {
        int offset = WriteHeader(destination, FrameTypes.Command, CommandPayloadBytes);
        BinaryPrimitives.WriteInt64LittleEndian(destination[offset..], command.RequestId);
        offset += sizeof(long);
        BinaryPrimitives.WriteInt64LittleEndian(destination[offset..], command.ClientSeq);
        offset += sizeof(long);
        destination[offset++] = command.Verb;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], command.Slot);
        offset += sizeof(ushort);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], command.CardId);
        return offset + sizeof(ushort);
    }

    /// <summary>写出完整 Ack 帧（<c>lastAppliedSeq i64</c>），与 <see cref="TryParseAck"/> 互逆。</summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <param name="lastAppliedSeq">客户端最后应用的 seq；取值原样写出，范围判定归宿主。</param>
    /// <returns>写出的整帧字节数（13）。</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 不足 13 字节。</exception>
    public static int WriteAck(Span<byte> destination, long lastAppliedSeq)
    {
        int offset = WriteHeader(destination, FrameTypes.Ack, AckPayloadBytes);
        BinaryPrimitives.WriteInt64LittleEndian(destination[offset..], lastAppliedSeq);
        return offset + AckPayloadBytes;
    }

    /// <summary>写出完整 Ping 帧（无 payload），与 <see cref="TryParsePing"/> 互逆。</summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <returns>写出的整帧字节数（5）。</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 不足 5 字节。</exception>
    public static int WritePing(Span<byte> destination) => WriteHeader(destination, FrameTypes.Ping, 0);

    /// <summary>写出长度前缀与 type 并返回固定头长；Batch/Sync 编码器复用同一处校验与布局。</summary>
    internal static int WriteHeader(Span<byte> destination, byte type, int payloadLength)
    {
        if (!FrameTypes.IsKnown(type))
        {
            throw new ArgumentOutOfRangeException(nameof(type), type, "未知帧类型。");
        }

        if (payloadLength < 0 || payloadLength > MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(payloadLength), payloadLength, "payload 超过 64KB 帧上限。");
        }

        int total = HeaderBytes + payloadLength;
        if (destination.Length < total)
        {
            throw new ArgumentException($"目标缓冲区至少需要 {total} 字节，实际 {destination.Length} 字节。", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)(1 + payloadLength));
        destination[LengthPrefixBytes] = type;
        return HeaderBytes;
    }
}
