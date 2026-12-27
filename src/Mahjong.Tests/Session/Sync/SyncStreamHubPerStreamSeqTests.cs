using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Xunit;

namespace Mahjong.Tests.Session.Sync;

/// <summary>
/// 覆盖 M2.6 T-2 判据 C1 与 C2：四类不可变值类型同步原语、闭集 SyncTag、ActionAnswer 不含 TileId，
/// 以及 SyncStreamHub 六条流各自维护严格连续 1..N Seq 与私有揭示隔离。
/// </summary>
public sealed class SyncStreamHubPerStreamSeqTests
{
    [Fact]
    public void SyncPrimitives_SatisfyValueTypeClosedTagAndNoTileIdOnActionAnswer()
    {
        // C1: SyncKind 恰有四类原语（1..4）
        SyncKind[] kinds = Enum.GetValues<SyncKind>();
        Assert.Equal([SyncKind.SyncValue, SyncKind.CardReveal, SyncKind.ActionAnswer, SyncKind.SeatControl], kinds);
        Assert.Equal((byte)1, (byte)SyncKind.SyncValue);
        Assert.Equal((byte)2, (byte)SyncKind.CardReveal);
        Assert.Equal((byte)3, (byte)SyncKind.ActionAnswer);
        Assert.Equal((byte)4, (byte)SyncKind.SeatControl);

        // C1: SyncTag 为闭集，含 Banker = 1 与终局 ReplaySeed = 2
        SyncTag[] tags = Enum.GetValues<SyncTag>();
        Assert.Equal([SyncTag.Banker, SyncTag.ReplaySeed], tags);
        Assert.Equal((byte)1, (byte)SyncTag.Banker);
        Assert.Equal((byte)2, (byte)SyncTag.ReplaySeed);

        // C1: 不可变值类型
        Assert.True(typeof(SyncRecord).IsValueType);
        Assert.True(typeof(SyncValuePayload).IsValueType);
        Assert.True(typeof(CardRevealPayload).IsValueType);
        Assert.True(typeof(ActionAnswerPayload).IsValueType);
        Assert.True(typeof(SeatControlPayload).IsValueType);

        // C1: ActionAnswerPayload 绝对不携带 TileId / CardId
        string[] answerPropNames = Array.ConvertAll(typeof(ActionAnswerPayload).GetProperties(), p => p.Name);
        Assert.DoesNotContain("TileId", answerPropNames);
        Assert.DoesNotContain("CardId", answerPropNames);
        Assert.Equal(["DecisionId", "Seat", "Verb", "Slot", "AuthorityTick"], answerPropNames);
    }

    [Fact]
    public void SyncStreamHub_MaintainsIndependentContiguousSeqPerStream_AndIsolatesPrivateReveals()
    {
        var hub = new SyncStreamHub();
        Assert.Equal(6, hub.AllStreams.Count);

        // 1. 公开 SyncValue（庄家）写入全部 6 条流
        hub.PublishSyncValue(new SyncValuePayload(SyncTag.Banker, 2, AuthorityTick: 1));

        // 2. 四座各自私有发牌揭示（每座 2 张），仅目标座与全景流收到
        hub.PublishCardReveal(new CardRevealPayload(ZoneKind.Hand, 0, 0, 1, RevealReason.Deal), privateViewerSeat: 0);
        hub.PublishCardReveal(new CardRevealPayload(ZoneKind.Hand, 0, 1, 5, RevealReason.Deal), privateViewerSeat: 0);
        hub.PublishCardReveal(new CardRevealPayload(ZoneKind.Hand, 1, 0, 9, RevealReason.Deal), privateViewerSeat: 1);
        hub.PublishCardReveal(new CardRevealPayload(ZoneKind.Hand, 2, 0, 13, RevealReason.Deal), privateViewerSeat: 2);
        hub.PublishCardReveal(new CardRevealPayload(ZoneKind.Hand, 3, 0, 17, RevealReason.Deal), privateViewerSeat: 3);

        // 3. 公开弃牌揭示 + 公开权威裁决 + 公开座位状态，全部 6 条流收到
        hub.PublishCardReveal(new CardRevealPayload(ZoneKind.Discard, 0, 0, 1, RevealReason.Discard), privateViewerSeat: null);
        hub.PublishActionAnswer(new ActionAnswerPayload(DecisionId: 1, Seat: 0, CommandVerb.Discard, Slot: 0, AuthorityTick: 4));
        hub.PublishSeatState(seat: 1, SeatState.Grace);

        // 验证每条流的期望记录条数：
        // 公共记录共 4 条（1 SyncValue + 1 公开 CardReveal + 1 ActionAnswer + 1 SeatControl）
        // Seat 0: 4 + 2 = 6
        // Seat 1/2/3: 4 + 1 = 5
        // Spectator: 4 + 0 = 4（零私有揭示）
        // Panorama: 4 + 5 = 9（全部私有揭示）
        AssertContiguousSeq(hub.ForSeat(0), expectedCount: 6);
        AssertContiguousSeq(hub.ForSeat(1), expectedCount: 5);
        AssertContiguousSeq(hub.ForSeat(2), expectedCount: 5);
        AssertContiguousSeq(hub.ForSeat(3), expectedCount: 5);
        AssertContiguousSeq(hub.ForSpectator(), expectedCount: 4);
        AssertContiguousSeq(hub.ForPanorama(), expectedCount: 9);

        // 验证座位 0 不含其他座位的私有揭示
        IReadOnlyList<SyncRecord> seat0Records = hub.ForSeat(0).GetRecordsFrom(1);
        foreach (SyncRecord record in seat0Records)
        {
            if (record.Kind == SyncKind.CardReveal && record.CardReveal.Reason == RevealReason.Deal)
            {
                Assert.Equal((byte)0, record.CardReveal.Seat);
            }
        }

        // 验证观战流不含任何私有发牌揭示
        IReadOnlyList<SyncRecord> spectatorRecords = hub.ForSpectator().GetRecordsFrom(1);
        Assert.DoesNotContain(spectatorRecords, r => r.Kind == SyncKind.CardReveal && r.CardReveal.Reason == RevealReason.Deal);
        Assert.Contains(spectatorRecords, r => r.Kind == SyncKind.CardReveal && r.CardReveal.Reason == RevealReason.Discard);

        // 验证全景流包含全部 5 条私有揭示与 1 条公开揭示
        IReadOnlyList<SyncRecord> panoramaRecords = hub.ForPanorama().GetRecordsFrom(1);
        int dealRevealCount = 0;
        foreach (SyncRecord record in panoramaRecords)
        {
            if (record.Kind == SyncKind.CardReveal && record.CardReveal.Reason == RevealReason.Deal)
            {
                dealRevealCount++;
            }
        }

        Assert.Equal(5, dealRevealCount);
    }

    [Fact]
    public void SyncStream_DrainAndGetRecordsFrom_AreNonDestructiveAndValidateArguments()
    {
        var hub = new SyncStreamHub();
        hub.PublishSyncValue(new SyncValuePayload(SyncTag.Banker, 0, 1));
        hub.PublishActionAnswer(new ActionAnswerPayload(1, 0, CommandVerb.Pass, 0, 2));

        ISyncStream stream = hub.ForViewer(0);
        Assert.Same(hub.ForSeat(0), stream);
        Assert.Same(hub.ForPanorama(), hub.ForViewer(SyncStreamViewer.PanoramaSeat));

        IReadOnlyList<SyncRecord> firstDrain = stream.Drain(0);
        IReadOnlyList<SyncRecord> secondDrain = stream.Drain(0);
        Assert.Equal(2, firstDrain.Count);
        Assert.Equal(firstDrain, secondDrain);

        IReadOnlyList<SyncRecord> delta = stream.Drain(1);
        Assert.Single(delta);
        Assert.Equal(2, delta[0].Seq);

        Assert.Empty(stream.Drain(2));
        Assert.Empty(stream.GetRecordsFrom(3));
        Assert.Equal(2, stream.GetRecordsFrom(0).Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Drain(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => hub.ForViewer(4));
    }

    private static void AssertContiguousSeq(ISyncStream stream, int expectedCount)
    {
        Assert.Equal(expectedCount, stream.LastSeq);
        IReadOnlyList<SyncRecord> records = stream.Drain(0);
        Assert.Equal(expectedCount, records.Count);
        for (int index = 0; index < records.Count; index++)
        {
            Assert.Equal(index + 1, records[index].Seq);
        }
    }
}
