using System.Buffers.Binary;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Stream;

/// <summary>
/// 一批解码后的子帧：批头三字段与按批内顺序排列的子帧。
/// <see cref="SeqBase"/> + i 即第 i 个子帧的 seq，与 <see cref="BatchEncoder"/> 的布局一一对应。
/// </summary>
/// <param name="Tick">本批所属 tick；同批子帧 tick 相同。</param>
/// <param name="SeqBase">本批第一帧的 seq；批内 seq 连续。</param>
/// <param name="Frames">子帧，顺序即线上顺序；payload 是入参内存的切片，不复制。</param>
public sealed record BatchFrame(
    long Tick,
    long SeqBase,
    IReadOnlyList<(byte EventType, ReadOnlyMemory<byte> Payload)> Frames)
{
    /// <summary>子帧个数，等于批头的 count 字段。</summary>
    public int Count => Frames.Count;
}

/// <summary>
/// Batch 帧解码器：<c>[tick i64][seqBase i64][count u16][(eventType u8, payload)…]</c>，小端，批头 18 字节。
/// 子帧块上限 <see cref="MaxSubFrameBlockBytes"/>（<c>FrameCodec.MaxPayloadBytes − 18</c>），故整段 payload
/// 不超过 <c>FrameCodec.MaxPayloadBytes</c>；<c>count = 0</c> 合法（空批仍占批头）；子帧数与 count 不符、
/// 出现尾随字节、子帧截断或类型不在该档可接受集合内，一律返回 false 且不解半批。
/// 子帧长度按该批所属流的 <see cref="VisibilityPolicy"/> 判定：手牌类子帧在不可见座位上是 2 字节降级形态。
/// </summary>
public static class BatchFrameReader
{
    /// <summary>批头字节数：tick 8B + seqBase 8B + count 2B。</summary>
    public const int HeaderBytes = BatchEncoder.HeaderPayloadBytes;

    /// <summary>子帧块字节上限：帧 payload 上限减去批头，即 65517。</summary>
    public const int MaxSubFrameBlockBytes = FrameCodec.MaxPayloadBytes - HeaderBytes;

    /// <summary>最小子帧字节数（类型 1B + 最短 payload 2B，如 HandCount），用于按窗口估算列表容量。</summary>
    private const int MinSubFrameBytes = 3;

    /// <summary>
    /// 解码一整个 Batch 帧的 payload（含 18 字节批头）。成功时不复制子帧 payload，只对入参内存切片。
    /// </summary>
    /// <param name="payload">Batch 帧的 payload，从 tick 首字节开始，长度为 18 + 子帧块。</param>
    /// <param name="profile">用途档，透传给 <see cref="StreamSubFrameReader.TryRead"/>。</param>
    /// <param name="policy">该批所属流的可见性策略，透传给 <see cref="StreamSubFrameReader.TryRead"/>。</param>
    /// <param name="frame">成功时为解码结果；失败时为 null。</param>
    /// <returns>批头、子帧数与子帧块布局全部自洽返回 true。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> 为 null。</exception>
    public static bool TryDecode(
        ReadOnlyMemory<byte> payload,
        SubFrameProfile profile,
        VisibilityPolicy policy,
        out BatchFrame frame)
    {
        ArgumentNullException.ThrowIfNull(policy);

        frame = null!;
        if (payload.Length < HeaderBytes)
        {
            return false;
        }

        int blockBytes = payload.Length - HeaderBytes;
        if (blockBytes > MaxSubFrameBlockBytes)
        {
            return false;
        }

        ReadOnlySpan<byte> header = payload.Span;
        long tick = BinaryPrimitives.ReadInt64LittleEndian(header);
        long seqBase = BinaryPrimitives.ReadInt64LittleEndian(header[sizeof(long)..]);
        ushort declared = BinaryPrimitives.ReadUInt16LittleEndian(header[(2 * sizeof(long))..]);

        // count 来自线上，不能直接拿去预分配：以窗口能容纳的子帧数封顶（空批为 0）。
        var frames = new List<(byte EventType, ReadOnlyMemory<byte> Payload)>(Math.Min(declared, blockBytes / MinSubFrameBytes));
        int cursor = HeaderBytes;
        for (int parsed = 0; parsed < declared; parsed++)
        {
            int available = payload.Length - cursor;
            if (!StreamSubFrameReader.TryRead(
                    payload,
                    cursor,
                    available,
                    profile,
                    policy,
                    out int consumed,
                    out byte eventType,
                    out ReadOnlyMemory<byte> subPayload,
                    out _,
                    out _))
            {
                return false;
            }

            frames.Add((eventType, subPayload));
            cursor += consumed;
        }

        if (cursor != payload.Length)
        {
            return false;
        }

        frame = new BatchFrame(tick, seqBase, frames);
        return true;
    }
}
