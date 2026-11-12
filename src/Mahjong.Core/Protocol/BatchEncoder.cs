using System.Buffers.Binary;

namespace Mahjong.Core.Protocol;

/// <summary>
/// Batch 帧编码器：<c>[u32 length][0x20][tick i64][seqBase i64][count u16][(eventType u8, payload)…]</c>。
/// 只做布局，子帧内容、<c>count</c> 与 <c>seqBase + i</c> 的连续性归调用方。
/// </summary>
public static class BatchEncoder
{
    /// <summary>Batch 自身的定长 payload：tick 8B + seqBase 8B + count 2B。</summary>
    public const int HeaderPayloadBytes = (2 * sizeof(long)) + sizeof(ushort);

    /// <summary>
    /// 写出完整 Batch 帧。<paramref name="payload"/> 是已拼好的子帧块（每个子帧 <c>eventType u8</c> + payload），原样跟在批头后。
    /// </summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <param name="header">批头三字段。</param>
    /// <param name="payload">子帧块。</param>
    /// <returns>写出的整帧字节数。</returns>
    /// <exception cref="ArgumentOutOfRangeException">子帧块超过帧上限。</exception>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 不足以容纳整帧。</exception>
    public static int Write(Span<byte> destination, in BatchHeader header, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > FrameCodec.MaxPayloadBytes - HeaderPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length, "Batch 子帧块超过帧上限。");
        }

        int offset = FrameCodec.WriteHeader(destination, FrameTypes.Batch, HeaderPayloadBytes + payload.Length);
        BinaryPrimitives.WriteInt64LittleEndian(destination[offset..], header.Tick);
        offset += sizeof(long);
        BinaryPrimitives.WriteInt64LittleEndian(destination[offset..], header.SeqBase);
        offset += sizeof(long);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], header.Count);
        offset += sizeof(ushort);
        payload.CopyTo(destination[offset..]);
        return offset + payload.Length;
    }
}
