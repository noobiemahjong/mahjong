using System.Buffers.Binary;

namespace Mahjong.Session.Stream;

/// <summary>
/// 同 tick 子帧的封包格式：<c>frameCount u16 小端 + (type u8 + payload)[]</c>，子帧按 seq 升序、无对齐。
/// 封包只给文件与传输提供批边界，不占 seq，也不形成 <see cref="StreamFrame"/>。
/// </summary>
internal static class BatchFramer
{
    /// <summary>封包头长度：frameCount 两字节。</summary>
    internal const int HeaderSize = 2;

    /// <summary>把同一 tick 的帧封成一批。</summary>
    /// <param name="frames">子帧，必须同 tick 且按 seq 升序；不得含 <see cref="StreamEventKind.Batch"/>。</param>
    /// <returns>封包字节；帧序即入参顺序。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="frames"/> 为 null。</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="frames"/> 为空、子帧数超过 65535、子帧跨 tick，或子帧种类是 <see cref="StreamEventKind.Batch"/>。
    /// </exception>
    internal static byte[] Encode(IReadOnlyList<StreamFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
        {
            throw new ArgumentException("批至少需要一帧。", nameof(frames));
        }

        if (frames.Count > ushort.MaxValue)
        {
            throw new ArgumentException("批的子帧数不得超过 65535。", nameof(frames));
        }

        long tick = frames[0].Tick;
        int size = HeaderSize;
        for (int index = 0; index < frames.Count; index++)
        {
            StreamFrame frame = frames[index];
            if (frame.Tick != tick)
            {
                throw new ArgumentException("同一批的帧必须来自同一 tick。", nameof(frames));
            }

            if (frame.Kind == StreamEventKind.Batch)
            {
                throw new ArgumentException("Batch 只作封包标记，不作为帧种类。", nameof(frames));
            }

            size += 1 + frame.Payload.Length;
        }

        byte[] buffer = new byte[size];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, HeaderSize), (ushort)frames.Count);
        int offset = HeaderSize;
        for (int index = 0; index < frames.Count; index++)
        {
            StreamFrame frame = frames[index];
            buffer[offset++] = (byte)frame.Kind;
            frame.Payload.Span.CopyTo(buffer.AsSpan(offset));
            offset += frame.Payload.Length;
        }

        return buffer;
    }
}
