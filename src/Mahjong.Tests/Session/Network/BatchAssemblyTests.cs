using System.Buffers.Binary;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Session.Stream;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// Batch 组批（A11/C12）：空 Drain 不发、按 tick 分组、seq 连续段切批、子帧 <c>seqBase + i</c>、
/// 同 tick 多批与超长子帧块在同拍再切一批。只测组批与编码布局，不建 socket；空 Drain 另加宿主源码顺序闸门。
/// </summary>
public sealed class BatchAssemblyTests
{
    [Fact]
    public void EmptyDrain_ProducesNoBatch()
    {
        Assert.Empty(BatchAssembler.Assemble([]));

        // 宿主级（F4）：空 Drain 在 `PumpOutbound` 取流之后、组批之前早退，不产帧也不入队（T-2 §8「空 Drain 不发」）。
        string hostSource = File.ReadAllText(
            Path.Combine(RepoPaths.Root, "src", "Mahjong.Session", "Network", "TcpSessionHost.cs"));
        int drained = hostSource.IndexOf("stream.Drain(connection.LastSentSeq)", StringComparison.Ordinal);
        int emptyGuard = hostSource.IndexOf("if (frames.Count == 0)", StringComparison.Ordinal);
        int assembled = hostSource.IndexOf("foreach (BatchPlan plan in BatchAssembler.Assemble(frames))", StringComparison.Ordinal);
        Assert.True(drained >= 0, "宿主未按 LastSentSeq 取流。");
        Assert.True(emptyGuard > drained, "宿主缺少空 Drain 早退。");
        Assert.True(assembled > emptyGuard, "空 Drain 早退必须早于组批。");
    }

    [Fact]
    public void SingleTickContiguousFrames_BecomeOneBatch()
    {
        BatchPlan plan = Assert.Single(BatchAssembler.Assemble(
        [
            Frame(1, 5, StreamEventKind.RoundStarted, 0xAA),
            Frame(2, 5, StreamEventKind.TurnStarted, 0x01, 0x02),
            Frame(3, 5, StreamEventKind.Meld),
        ]));

        Assert.Equal(5, plan.Tick);
        Assert.Equal(1, plan.SeqBase);
        Assert.Equal((ushort)3, plan.Count);
        Assert.Equal(1 + 1 + 1 + 2 + 1, plan.Payload.Length);
    }

    [Fact]
    public void SeqGap_SplitsIntoConsecutiveSegments()
    {
        IReadOnlyList<BatchPlan> plans = BatchAssembler.Assemble(
        [
            Frame(1, 9, StreamEventKind.RoundStarted),
            Frame(2, 9, StreamEventKind.TurnStarted),
            Frame(4, 9, StreamEventKind.Discarded),
        ]);

        Assert.Equal(2, plans.Count);
        Assert.Equal((1, (ushort)2), (plans[0].SeqBase, plans[0].Count));
        Assert.Equal((4, (ushort)1), (plans[1].SeqBase, plans[1].Count));
        Assert.All(plans, plan => Assert.Equal(9, plan.Tick));
    }

    [Fact]
    public void DifferentTicks_AreNeverMixed()
    {
        IReadOnlyList<BatchPlan> plans = BatchAssembler.Assemble(
        [
            Frame(1, 5, StreamEventKind.RoundStarted),
            Frame(2, 5, StreamEventKind.TurnStarted),
            Frame(3, 6, StreamEventKind.Discarded),
            Frame(4, 6, StreamEventKind.Meld),
        ]);

        Assert.Equal(2, plans.Count);
        Assert.Equal((5L, 1L, (ushort)2), (plans[0].Tick, plans[0].SeqBase, plans[0].Count));
        Assert.Equal((6L, 3L, (ushort)2), (plans[1].Tick, plans[1].SeqBase, plans[1].Count));
    }

    [Fact]
    public void SameTickMultipleSegments_SplitAtEveryGap()
    {
        IReadOnlyList<BatchPlan> plans = BatchAssembler.Assemble(
        [
            Frame(1, 2, StreamEventKind.RoundStarted),
            Frame(3, 2, StreamEventKind.TurnStarted),
            Frame(4, 2, StreamEventKind.Discarded),
            Frame(6, 2, StreamEventKind.Meld),
        ]);

        Assert.Equal(3, plans.Count);
        Assert.Equal([1L, 3L, 6L], plans.Select(plan => plan.SeqBase).ToArray());
        Assert.Equal([1, 2, 1], plans.Select(plan => (int)plan.Count).ToArray());
    }

    [Fact]
    public void EncodedBatch_CarriesSeqBaseAndChildFramesInOrder()
    {
        BatchPlan plan = Assert.Single(BatchAssembler.Assemble(
        [
            Frame(7, 3, StreamEventKind.RoundStarted, 0xAA),
            Frame(8, 3, StreamEventKind.TurnStarted, 0x01, 0x02),
        ]));

        byte[] buffer = new byte[FrameCodec.HeaderBytes + BatchEncoder.HeaderPayloadBytes + plan.Payload.Length];
        int length = BatchEncoder.Write(buffer, new BatchHeader(plan.Tick, plan.SeqBase, plan.Count), plan.Payload);

        Assert.True(FrameCodec.TryReadFrame(buffer.AsSpan(0, length), out byte type, out ReadOnlySpan<byte> payload));
        Assert.Equal(FrameTypes.Batch, type);
        Assert.Equal(3, BinaryPrimitives.ReadInt64LittleEndian(payload));
        Assert.Equal(7, BinaryPrimitives.ReadInt64LittleEndian(payload[8..]));
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(payload[16..]));

        ReadOnlySpan<byte> children = payload[BatchEncoder.HeaderPayloadBytes..];
        Assert.Equal((byte)StreamEventKind.RoundStarted, children[0]);
        Assert.Equal((byte)0xAA, children[1]);
        Assert.Equal((byte)StreamEventKind.TurnStarted, children[2]);
        Assert.Equal((byte)0x01, children[3]);
        Assert.Equal((byte)0x02, children[4]);
        Assert.Equal(5, children.Length);
    }

    [Fact]
    public void OversizedChildBlock_IsSplitIntoSeveralBatchesWithinTheSameTick()
    {
        StreamFrame[] frames = [.. Enumerable.Range(1, 40)
            .Select(seq => Frame(seq, 11, StreamEventKind.Discarded, new byte[2000]))];

        IReadOnlyList<BatchPlan> plans = BatchAssembler.Assemble(frames);

        Assert.Equal(2, plans.Count);
        Assert.Equal((1, (ushort)32), (plans[0].SeqBase, plans[0].Count));
        Assert.Equal((33, (ushort)8), (plans[1].SeqBase, plans[1].Count));
        Assert.All(plans, plan => Assert.True(plan.Payload.Length <= BatchAssembler.MaxChildPayloadBytes));
        Assert.All(plans, plan => Assert.Equal(11, plan.Tick));
    }

    private static StreamFrame Frame(long seq, long tick, StreamEventKind kind, params byte[] payload) =>
        new(seq, tick, kind, payload);
}
