using System.Buffers;
using Mahjong.Core.Protocol;
using Mahjong.Session.Stream;

namespace Mahjong.Session.Network;

/// <summary>
/// 一批待编码的子帧：批头三字段与已拼好的子帧块（每个子帧 <c>eventType u8</c> + payload）。
/// <see cref="SeqBase"/> + i 即第 i 个子帧的 seq，与 <see cref="BatchEncoder"/> 的布局一一对应。
/// </summary>
/// <param name="Tick">本批所属 tick；同批子帧 tick 相同。</param>
/// <param name="SeqBase">本批第一帧的 seq；批内 seq 连续。</param>
/// <param name="Count">子帧个数。</param>
/// <param name="Payload">子帧块字节。</param>
internal readonly record struct BatchPlan(long Tick, long SeqBase, ushort Count, byte[] Payload);

/// <summary>
/// Batch 组批（T-2 §4/§6、D-M2-26、C12）：把 <c>stream.Drain(lastSentSeq)</c> 取到的新帧按
/// <see cref="StreamFrame.Tick"/> 分组、组内按 seq 连续段切批；空输入不产批。跨 tick 不混批，
/// seq 缺口（本流不可见的事件被跳过）在缺口处断开，保证子帧 <c>seqBase + i</c> 连续。
/// 只做分组与布局，不解释 payload、不发帧。
/// </summary>
internal static class BatchAssembler
{
    /// <summary>一批子帧块可用的最大字节数：帧 payload 上限减去 Batch 批头（tick/seqBase/count 18 字节）。</summary>
    internal const int MaxChildPayloadBytes = FrameCodec.MaxPayloadBytes - BatchEncoder.HeaderPayloadBytes;

    /// <summary>
    /// 组批。<paramref name="frames"/> 按 seq 升序（<c>Drain</c> 的顺序），返回按输入顺序排列的批。
    /// </summary>
    /// <param name="frames">新取到的流帧；空列表返回空批列表（空 Drain 不发）。</param>
    /// <returns>可逐条编码的批计划。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="frames"/> 为 null。</exception>
    /// <exception cref="InvalidOperationException">单帧 payload 单独就超出 Batch 子帧块上限。</exception>
    internal static IReadOnlyList<BatchPlan> Assemble(IReadOnlyList<StreamFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
        {
            return Array.Empty<BatchPlan>();
        }

        List<BatchPlan> plans = [];
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxChildPayloadBytes);
        try
        {
            int index = 0;
            while (index < frames.Count)
            {
                long tick = frames[index].Tick;
                long seqBase = frames[index].Seq;
                long previousSeq = seqBase - 1;
                int bytes = 0;
                ushort count = 0;

                while (index < frames.Count)
                {
                    StreamFrame frame = frames[index];
                    if (frame.Tick != tick)
                    {
                        break;
                    }

                    if (count > 0 && frame.Seq != previousSeq + 1)
                    {
                        // 本流不可见事件被跳过留下的 seq 缺口：另起一批，不把缺口当连续。
                        break;
                    }

                    int childBytes = 1 + frame.Payload.Length;
                    if (childBytes > MaxChildPayloadBytes)
                    {
                        throw new InvalidOperationException(
                            $"单帧 payload {frame.Payload.Length} 字节超过 Batch 子帧块上限 {MaxChildPayloadBytes} 字节。");
                    }

                    if (count > 0 && bytes + childBytes > MaxChildPayloadBytes)
                    {
                        // 本拍装不下：同 tick 再起一批（不再靠拆单帧）。
                        break;
                    }

                    if (count == ushort.MaxValue)
                    {
                        break;
                    }

                    buffer[bytes++] = (byte)frame.Kind;
                    frame.Payload.Span.CopyTo(buffer.AsSpan(bytes));
                    bytes += frame.Payload.Length;
                    previousSeq = frame.Seq;
                    count++;
                    index++;
                }

                plans.Add(new BatchPlan(tick, seqBase, count, buffer.AsSpan(0, bytes).ToArray()));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return plans;
    }
}
