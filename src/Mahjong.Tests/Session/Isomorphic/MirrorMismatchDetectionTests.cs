using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Isomorphic;

/// <summary>
/// M2.6 T-3b 判据 C8 错序/缺帧/字段错位同步记录检测测试：
/// 向运行中的镜像会话注入缺号、乱序、种类错位、DecisionId 错位或 CardReveal 字段错位记录，
/// 断言立即抛 <see cref="SyncStreamMismatchException"/> 且镜像状态停止推进。
/// </summary>
[Collection("table-catalog")]
public sealed class MirrorMismatchDetectionTests
{
    private readonly TableCatalogFixture _fixture;

    public MirrorMismatchDetectionTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void C8_MissingFrameSeqGap_ThrowsImmediatelyOnEnqueue_AndStopsAdvancing()
    {
        IReadOnlyList<SyncRecord> records = RecordAuthorityStream(seed: 11, SyncStreamViewer.ForSeat(0));
        Assert.True(records.Count > 20);

        var channel = new MirrorSyncChannel(SyncStreamViewer.ForSeat(0));
        IsomorphicGameSession mirror = CreateMirror(channel);
        mirror.Start();

        // 正常入队前 5 条，然后跳过第 6 条直接入队第 7 条 → 立即抛 SyncStreamMismatchException
        for (int i = 0; i < 5; i++)
        {
            channel.Enqueue(records[i]);
        }

        mirror.Step(1);
        long decisionBefore = mirror.CurrentDecisionId;

        Assert.Throws<SyncStreamMismatchException>(() => channel.Enqueue(records[6]));
        Assert.Equal(5, channel.LastEnqueuedSeq);
        Assert.Equal(decisionBefore, mirror.CurrentDecisionId);
    }

    [Fact]
    public void C8_OutOfOrderRecordsWithRewrittenSeq_ThrowsImmediatelyOnStep_AndStopsAdvancing()
    {
        IReadOnlyList<SyncRecord> records = RecordAuthorityStream(seed: 12, SyncStreamViewer.Panorama);
        // 找到第一条 ActionAnswer 记录，并与下一条记录互换（重写连续 Seq 绕过入队检查，测试流程消费期错序检测）
        int answerIndex = -1;
        for (int i = 0; i + 1 < records.Count; i++)
        {
            if (records[i].Kind == SyncKind.ActionAnswer && records[i + 1].Kind != SyncKind.ActionAnswer && records[i + 1].Kind != SyncKind.SeatControl)
            {
                answerIndex = i;
                break;
            }
        }

        Assert.True(answerIndex >= 0);

        var channel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        IsomorphicGameSession mirror = CreateMirror(channel);
        mirror.Start();

        for (int i = 0; i < answerIndex; i++)
        {
            channel.Enqueue(records[i]);
        }

        mirror.Step(1);
        long decisionBefore = mirror.CurrentDecisionId;

        // 互换 answerIndex 与 answerIndex+1 并保持 Seq 连续
        channel.Enqueue(records[answerIndex + 1].WithSeq(records[answerIndex].Seq));
        channel.Enqueue(records[answerIndex].WithSeq(records[answerIndex + 1].Seq));

        Assert.Throws<SyncStreamMismatchException>(() => mirror.Step(2));
        Assert.Equal(decisionBefore, mirror.CurrentDecisionId);
        Assert.False(mirror.IsGameOver);
    }

    [Fact]
    public void C8_CorruptedActionAnswerDecisionId_ThrowsImmediatelyOnStep()
    {
        IReadOnlyList<SyncRecord> records = RecordAuthorityStream(seed: 13, SyncStreamViewer.Spectator);
        int answerIndex = -1;
        for (int i = 0; i < records.Count; i++)
        {
            if (records[i].Kind == SyncKind.ActionAnswer)
            {
                answerIndex = i;
                break;
            }
        }

        Assert.True(answerIndex >= 0);

        var channel = new MirrorSyncChannel(SyncStreamViewer.Spectator);
        IsomorphicGameSession mirror = CreateMirror(channel);
        mirror.Start();

        for (int i = 0; i < answerIndex; i++)
        {
            channel.Enqueue(records[i]);
        }

        mirror.Step(1);
        ActionAnswerPayload original = records[answerIndex].ActionAnswer;
        ActionAnswerPayload corrupted = original with { DecisionId = original.DecisionId + 99 };
        channel.Enqueue(SyncRecord.FromActionAnswer(corrupted, records[answerIndex].Seq));

        Assert.Throws<SyncStreamMismatchException>(() => mirror.Step(2));
        Assert.Equal(0, channel.LastAppliedSeq < records[answerIndex].Seq ? 0 : 1);
    }

    [Fact]
    public void C8_CorruptedCardRevealSlot_ThrowsImmediatelyOnStep()
    {
        IReadOnlyList<SyncRecord> records = RecordAuthorityStream(seed: 14, SyncStreamViewer.ForSeat(0));
        int revealIndex = -1;
        for (int i = 0; i < records.Count; i++)
        {
            if (records[i].Kind == SyncKind.CardReveal && records[i].CardReveal.Reason == RevealReason.Deal)
            {
                revealIndex = i;
                break;
            }
        }

        Assert.True(revealIndex >= 0);

        var channel = new MirrorSyncChannel(SyncStreamViewer.ForSeat(0));
        IsomorphicGameSession mirror = CreateMirror(channel);
        mirror.Start();

        for (int i = 0; i < revealIndex; i++)
        {
            channel.Enqueue(records[i]);
        }

        mirror.Step(1);
        CardRevealPayload original = records[revealIndex].CardReveal;
        CardRevealPayload wrongSlot = original with { Slot = (ushort)(original.Slot + 1) };
        channel.Enqueue(SyncRecord.FromCardReveal(wrongSlot, records[revealIndex].Seq));

        Assert.Throws<SyncStreamMismatchException>(() => mirror.Step(2));
        Assert.True(channel.PendingCount > 0);
    }

    private IReadOnlyList<SyncRecord> RecordAuthorityStream(ulong seed, SyncStreamViewer viewer)
    {
        IsomorphicGameSession authority = IsomorphicSessionFactory.CreateFourBots(
            SessionTestSupport.Content, _fixture.Catalog, seed);
        authority.Start();
        long tick = 0;
        while (authority.CurrentDecisionId < 10 && !authority.IsGameOver)
        {
            authority.Step(++tick);
        }

        ISyncStream stream = viewer.Kind switch
        {
            SyncStreamViewerKind.Seat => authority.StreamHub!.ForSeat(viewer.Seat),
            SyncStreamViewerKind.Spectator => authority.StreamHub!.ForSpectator(),
            _ => authority.StreamHub!.ForPanorama(),
        };
        return stream.GetRecordsFrom(1);
    }

    private IsomorphicGameSession CreateMirror(MirrorSyncChannel channel) =>
        IsomorphicSessionFactory.CreateMirror(
            new SessionConfig(HumanSeat: null, BotCount: 4, TickRate: 10),
            SessionTestSupport.Content,
            _fixture.Catalog,
            channel);
}
