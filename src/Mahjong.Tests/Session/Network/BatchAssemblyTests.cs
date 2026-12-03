using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// <c>SyncBatch</c> 组批（C1/C3）：空 Drain 不发、严格连续 Seq 组装、非法跳号立即抛错、
/// 编码后 <c>seqBase + i</c> 连续且超 64KB 自动同拍切批。
/// </summary>
public sealed class BatchAssemblyTests
{
    [Fact]
    public void EmptyDrain_ProducesNoBatch()
    {
        Assert.Empty(BatchAssembler.Assemble(tick: 1, []));

        // 宿主级闸门：空 Drain 在 PumpOutbound 取流之后、组批之前早退，不产帧也不入队。
        string hostSource = File.ReadAllText(
            Path.Combine(RepoPaths.Root, "src", "Mahjong.Session", "Network", "TcpSessionHost.cs"));
        int drained = hostSource.IndexOf("stream.Drain(connection.LastSentSeq)", StringComparison.Ordinal);
        int emptyGuard = hostSource.IndexOf("if (records.Count == 0)", StringComparison.Ordinal);
        int assembled = hostSource.IndexOf("foreach (SyncBatchPlan plan in BatchAssembler.Assemble(tick, records))", StringComparison.Ordinal);
        Assert.True(drained >= 0, "宿主未按 LastSentSeq 取流。");
        Assert.True(emptyGuard > drained, "宿主缺少空 Drain 早退。");
        Assert.True(assembled > emptyGuard, "空 Drain 早退必须早于组批。");
    }

    [Fact]
    public void ContiguousRecords_BecomeOneSyncBatch()
    {
        SyncBatchPlan plan = Assert.Single(BatchAssembler.Assemble(
            tick: 5,
            [
                SyncRecord.FromSyncValue(new SyncValuePayload(SyncTag.Banker, 0, 1), seq: 1),
                SyncRecord.FromCardReveal(new CardRevealPayload(ZoneKind.Hand, 0, 0, 1, RevealReason.Deal), seq: 2),
                SyncRecord.FromActionAnswer(new ActionAnswerPayload(1, 0, CommandVerb.Discard, 0, 5), seq: 3),
            ]));

        Assert.Equal(5, plan.Tick);
        Assert.Equal(1, plan.SeqBase);
        Assert.Equal((ushort)3, plan.Count);
        Assert.Equal(SyncBatchRecordKind.SyncValue, plan.Records[0].Kind);
        Assert.Equal(SyncBatchRecordKind.CardReveal, plan.Records[1].Kind);
        Assert.Equal(SyncBatchRecordKind.ActionAnswer, plan.Records[2].Kind);
    }

    [Fact]
    public void SeqGap_ThrowsBecausePerStreamSeqMustBeStrictlyContiguous()
    {
        SyncRecord[] withGap =
        [
            SyncRecord.FromSeatControl(SeatControlPayload.ForSeatState(0, SeatState.Online), seq: 1),
            SyncRecord.FromSeatControl(SeatControlPayload.ForSeatState(1, SeatState.Bot), seq: 3),
        ];

        Assert.Throws<InvalidOperationException>(() => BatchAssembler.Assemble(tick: 9, withGap));
    }

    [Fact]
    public void EncodedSyncBatch_RoundTripsHeaderAndRecordsInOrder()
    {
        SyncBatchPlan plan = Assert.Single(BatchAssembler.Assemble(
            tick: 3,
            [
                SyncRecord.FromCardReveal(new CardRevealPayload(ZoneKind.Discard, 1, 0, 25, RevealReason.Discard), seq: 7),
                SyncRecord.FromActionAnswer(new ActionAnswerPayload(4, 1, CommandVerb.Discard, 2, 3), seq: 8),
            ]));

        byte[] buffer = new byte[SyncBatchCodec.GetFrameSize(plan.Records)];
        int length = SyncBatchCodec.WriteFrame(buffer, new SyncBatchHeader(plan.Tick, plan.SeqBase, plan.Count), plan.Records);

        Assert.True(SyncBatchCodec.TryReadFrame(buffer.AsSpan(0, length), out SyncBatchHeader header, out SyncBatchRecord[] decoded));
        Assert.Equal(new SyncBatchHeader(3, 7, 2), header);
        Assert.Equal(2, decoded.Length);
        Assert.Equal(SyncBatchRecordKind.CardReveal, decoded[0].Kind);
        Assert.Equal((ushort)25, decoded[0].TileId);
        Assert.Equal(SyncBatchRecordKind.ActionAnswer, decoded[1].Kind);
        Assert.Equal(4L, decoded[1].DecisionId);
        Assert.Equal((ushort)2, decoded[1].Slot);
    }

    [Fact]
    public void OversizedRecordBlock_IsSplitIntoSeveralBatchesWithinTheSameTick()
    {
        // 每条 ActionAnswer 编码为 21 字节；3500 条 = 73500 字节 > 65517 字节单批上限，必切为 2 批。
        SyncRecord[] records = new SyncRecord[3500];
        for (int index = 0; index < records.Length; index++)
        {
            records[index] = SyncRecord.FromActionAnswer(
                new ActionAnswerPayload(index + 1, 0, CommandVerb.Pass, 0, 11),
                seq: index + 1);
        }

        IReadOnlyList<SyncBatchPlan> plans = BatchAssembler.Assemble(tick: 11, records);

        Assert.Equal(2, plans.Count);
        Assert.Equal(1, plans[0].SeqBase);
        Assert.Equal(plans[0].SeqBase + plans[0].Count, plans[1].SeqBase);
        Assert.Equal(records.Length, plans[0].Count + plans[1].Count);
        Assert.All(plans, plan =>
        {
            Assert.Equal(11, plan.Tick);
            Assert.True(SyncBatchCodec.GetPayloadSize(plan.Records) <= FrameCodec.MaxPayloadBytes);
        });
    }
}
