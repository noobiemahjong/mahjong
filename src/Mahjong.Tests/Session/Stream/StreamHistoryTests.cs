using Mahjong.Session.Stream;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Stream;

/// <summary>
/// 历史读取契约：GetFramesFrom(1) 覆盖整场、seq == 1 可整场重放、Drain 起点排他；
/// 历史读取无破坏性，已取快照不被后续追加改变。
/// </summary>
public sealed class StreamHistoryTests
{
    [Fact]
    public void GetFramesFromOne_CoversTheWholeSourceSequence()
    {
        IReadOnlyList<StreamFrame> frames = WholeHistory();

        // C4/C9：整场重放帧数 == LastSeq == 源事件数，seq 逐项从 1 连续。
        Assert.Equal(18, frames.Count);
        Assert.Equal(18L, frames[^1].Seq);
        for (int index = 0; index < frames.Count; index++)
        {
            Assert.Equal(index + 1L, frames[index].Seq);
        }

        Assert.Equal(frames.Select(frame => frame.Seq), BuildStream().GetFramesFrom(1).Select(frame => frame.Seq));
    }

    [Fact]
    public void GetFramesFrom_IsInclusive_AndDoesNotConsume()
    {
        var source = new FakeStreamSource();
        AppendEighteen(source);
        ISessionStream panorama = new SessionStreamFactory(source).ForPanorama();

        // C4：含入参 seq。
        IReadOnlyList<StreamFrame> fromFive = panorama.GetFramesFrom(5);
        Assert.Equal(14, fromFive.Count);
        Assert.Equal(5L, fromFive[0].Seq);
        Assert.Equal(18L, fromFive[^1].Seq);

        // 重复调用结果一致；且不影响 Drain 的起点。
        Assert.Equal(fromFive.Select(frame => frame.Seq), panorama.GetFramesFrom(5).Select(frame => frame.Seq));
        Assert.Equal(18, panorama.Drain(0).Count);
        Assert.Equal(14, panorama.Drain(4).Count);
    }

    [Fact]
    public void GetFramesFrom_AtZeroOrNegative_ReturnsWholeHistory()
    {
        ISessionStream panorama = BuildStream();

        // C4：seqInclusive <= 1 即整场。
        Assert.Equal(18, panorama.GetFramesFrom(0).Count);
        Assert.Equal(18, panorama.GetFramesFrom(1).Count);
        Assert.Equal(18, panorama.GetFramesFrom(-3).Count);
        Assert.Equal(1L, panorama.GetFramesFrom(-3)[0].Seq);
    }

    [Fact]
    public void GetFramesFrom_BeyondLastSeq_ReturnsEmpty()
    {
        ISessionStream panorama = BuildStream();

        // C4：大于 LastSeq 返回空列表；空源同样返回空。
        Assert.Empty(panorama.GetFramesFrom(19));
        Assert.Empty(panorama.GetFramesFrom(1_000));
        Assert.Empty(new SessionStreamFactory(new FakeStreamSource()).ForPanorama().GetFramesFrom(1));
    }

    [Fact]
    public void Drain_StartIsExclusive()
    {
        ISessionStream panorama = BuildStream();

        // C4：Drain(5) 的首帧是 6；整条结果集不含 5。
        IReadOnlyList<StreamFrame> frames = panorama.Drain(5);
        Assert.Equal(13, frames.Count);
        Assert.Equal(6L, frames[0].Seq);
        Assert.DoesNotContain(frames, frame => frame.Seq == 5);
        Assert.Equal(1L, panorama.Drain(0)[0].Seq);
        Assert.Empty(panorama.Drain(18));
    }

    [Fact]
    public void ReplayFromSeqOne_MatchesLiveConsumptionFrameByFrame()
    {
        var source = new FakeStreamSource();
        var factory = new SessionStreamFactory(source);
        ISessionStream panorama = factory.ForPanorama();
        List<StreamFrame> live = [];
        long cursor = 0;

        // 边追加边增量读，再把累计结果与 GetFramesFrom(1) 逐帧比对。
        for (int round = 0; round < 6; round++)
        {
            for (int index = 0; index < 3; index++)
            {
                source.Append(StreamTestData.Create(StreamTestData.Kinds[(round * 3 + index) % 13]));
            }

            foreach (StreamFrame frame in panorama.Drain(cursor))
            {
                live.Add(frame);
                cursor = frame.Seq;
            }
        }

        IReadOnlyList<StreamFrame> replay = panorama.GetFramesFrom(1);
        Assert.Equal(18, live.Count);
        Assert.Equal(live.Count, replay.Count);
        for (int index = 0; index < replay.Count; index++)
        {
            Assert.Equal(live[index].Seq, replay[index].Seq);
            Assert.Equal(live[index].Tick, replay[index].Tick);
            Assert.Equal(live[index].Kind, replay[index].Kind);
            Assert.Equal(live[index].Payload.ToArray(), replay[index].Payload.ToArray());
        }
    }

    [Fact]
    public void Snapshot_IsNotChangedByLaterAppends()
    {
        var source = new FakeStreamSource();
        AppendEighteen(source);
        ISessionStream panorama = new SessionStreamFactory(source).ForPanorama();

        IReadOnlyList<StreamFrame> snapshot = panorama.GetFramesFrom(1);
        Assert.Equal(18, snapshot.Count);

        // C4/C9：已取快照是独立只读副本，追加只影响后续读取。
        source.Append(StreamTestData.Create(StreamEventKind.Discarded));
        source.Append(StreamTestData.Create(StreamEventKind.Discarded));
        Assert.Equal(18, snapshot.Count);
        Assert.Equal(20, panorama.GetFramesFrom(1).Count);
        Assert.Equal(2, panorama.Drain(18).Count);
    }

    private static IReadOnlyList<StreamFrame> WholeHistory()
    {
        var source = new FakeStreamSource();
        AppendEighteen(source);
        return new SessionStreamFactory(source).ForPanorama().GetFramesFrom(1);
    }

    private static ISessionStream BuildStream()
    {
        var source = new FakeStreamSource();
        AppendEighteen(source);
        return new SessionStreamFactory(source).ForPanorama();
    }

    private static void AppendEighteen(FakeStreamSource source)
    {
        StreamTestData.AppendAllKinds(source);
        for (int index = 0; index < 5; index++)
        {
            source.Append(StreamTestData.Create(StreamEventKind.Discarded));
        }
    }
}
