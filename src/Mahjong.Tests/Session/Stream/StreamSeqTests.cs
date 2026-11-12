using Mahjong.Session.Stream;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Stream;

/// <summary>
/// seq 与增量读取契约：13 个事件各占一个 seq、从 1 起连续；六条流对同一事件取同一 seq；
/// 请求打开帧只投目标座与全景，其余流整帧缺失且不复用该 seq；
/// Drain(n) 只返回 Seq &gt; n 的帧且不移动流内游标；GetFramesFrom(n) 含 seq == n。
/// 期望值全部手写自 T-1 §4，不调用被测实现生成。
/// </summary>
public sealed class StreamSeqTests
{
    [Fact]
    public void SixStreams_ShareSeqAndTickForAllThirteenKinds()
    {
        var source = new FakeStreamSource();
        StreamTestData.AppendAllKinds(source);
        var factory = new SessionStreamFactory(source);

        // C4：六条流（4 座 + 观战 + 全景）对同一事件取同一 seq；C11：请求帧（第 8 条）只投目标座 2 与全景。
        long[] allSeq = [.. Enumerable.Range(1, 13).Select(value => (long)value)];
        long[] withoutRequest = [.. allSeq.Where(seq => seq != 8)];
        ISessionStream[] streams = SixStreams(factory);
        Assert.Equal(6, streams.Length);
        for (int streamIndex = 0; streamIndex < streams.Length; streamIndex++)
        {
            ISessionStream stream = streams[streamIndex];
            long[] expectedSeq = stream.Visibility.CanSeeRequestOpened(StreamTestData.DefaultSeat)
                ? allSeq
                : withoutRequest;
            IReadOnlyList<StreamFrame> frames = stream.GetFramesFrom(1);
            Assert.Equal(expectedSeq.Length, frames.Count);
            Assert.Equal(expectedSeq, frames.Select(frame => frame.Seq).ToArray());
            Assert.Equal(expectedSeq, frames.Select(frame => frame.Tick).ToArray());
            Assert.Equal(13L, stream.LastSeq);
        }

        // C4/C11：同一事件 Seq/Tick/种类跨流相同；不可见的请求帧在对应流上整帧缺失，不存在 0B 帧或 seq 改号。
        IReadOnlyList<StreamFrame> panoramaFrames = streams[5].GetFramesFrom(1);
        Assert.Equal(13, panoramaFrames.Count);
        foreach (StreamFrame reference in panoramaFrames)
        {
            foreach (ISessionStream stream in streams)
            {
                StreamFrame[] matches =
                [
                    .. stream.GetFramesFrom(1).Where(frame => frame.Seq == reference.Seq),
                ];
                bool visible = reference.Kind != StreamEventKind.RequestOpened
                    || stream.Visibility.CanSeeRequestOpened(StreamTestData.DefaultSeat);
                Assert.Equal(visible, matches.Length == 1);
                if (matches.Length == 1)
                {
                    Assert.Equal(reference.Kind, matches[0].Kind);
                    Assert.Equal(reference.Tick, matches[0].Tick);
                }
            }
        }
    }

    [Fact]
    public void Seq_StartsAtOne_AndContinuesAcrossLaterAppends()
    {
        var source = new FakeStreamSource();
        var factory = new SessionStreamFactory(source);
        ISessionStream panorama = factory.ForPanorama();

        // C4：空流 LastSeq 为 0，不返回 null。
        Assert.Equal(0L, panorama.LastSeq);
        Assert.Empty(panorama.GetFramesFrom(1));

        source.Append(StreamTestData.Create(StreamEventKind.SeatStateChanged));
        source.Append(StreamTestData.Create(StreamEventKind.Discarded));
        Assert.Equal(new long[] { 1, 2 }, panorama.GetFramesFrom(1).Select(frame => frame.Seq));
        Assert.Equal(2L, panorama.LastSeq);

        source.Append(StreamTestData.Create(StreamEventKind.RoundStarted));
        Assert.Equal(new long[] { 1, 2, 3 }, panorama.GetFramesFrom(1).Select(frame => frame.Seq));
        Assert.Equal(3L, panorama.LastSeq);
        Assert.Equal(new long[] { 3 }, panorama.Drain(2).Select(frame => frame.Seq));
    }

    [Fact]
    public void Drain_ReturnsOnlyFramesWithSeqGreaterThanCursor()
    {
        var source = new FakeStreamSource();
        StreamTestData.AppendAllKinds(source);
        var factory = new SessionStreamFactory(source);
        ISessionStream panorama = factory.ForPanorama();

        // C4：Drain(n) 的帧集合恰为 {n+1 … LastSeq}，不多不少。
        for (long cursor = 0; cursor <= 13; cursor++)
        {
            IReadOnlyList<StreamFrame> frames = panorama.Drain(cursor);
            Assert.Equal(13 - (int)cursor, frames.Count);
            for (int index = 0; index < frames.Count; index++)
            {
                long seq = frames[index].Seq;
                Assert.True(seq > cursor, $"Drain({cursor}) 返回了 seq={seq}，违反起点排他。");
                Assert.Equal(cursor + 1 + index, seq);
            }
        }
    }

    [Fact]
    public void Drain_IsRepeatable_AndDoesNotMoveStreamCursor()
    {
        var source = new FakeStreamSource();
        StreamTestData.AppendAllKinds(source);
        var factory = new SessionStreamFactory(source);
        ISessionStream panorama = factory.ForPanorama();

        // C4：流自身不记游标，同一入参重复调用结果逐字节相同，调用方各自推进。
        IReadOnlyList<StreamFrame> first = panorama.Drain(4);
        IReadOnlyList<StreamFrame> second = panorama.Drain(4);
        Assert.Equal(9, first.Count);
        Assert.Equal(9, second.Count);
        for (int index = 0; index < first.Count; index++)
        {
            Assert.Equal(first[index].Seq, second[index].Seq);
            Assert.Equal(first[index].Kind, second[index].Kind);
            Assert.Equal(first[index].Payload.ToArray(), second[index].Payload.ToArray());
        }

        Assert.Equal(new long[] { 1, 2, 3, 4 }, panorama.Drain(0).Take(4).Select(frame => frame.Seq));
    }

    [Fact]
    public void Drain_RejectsNegativeCursor()
    {
        var source = new FakeStreamSource();
        var factory = new SessionStreamFactory(source);

        // C4：负起点在编码前即被拒绝，且不产生帧。
        Assert.Throws<ArgumentOutOfRangeException>(() => factory.ForPanorama().Drain(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => factory.ForSeat(0).Drain(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => factory.ForSpectator().Drain(long.MinValue));
        Assert.Equal(0L, factory.ForPanorama().LastSeq);
    }

    [Fact]
    public void Drain_AtOrBeyondLastSeq_ReturnsEmpty()
    {
        var source = new FakeStreamSource();
        StreamTestData.AppendAllKinds(source);
        var factory = new SessionStreamFactory(source);

        // C4：空结果是空列表（不是 null），且不因越界抛异常。
        Assert.Empty(factory.ForPanorama().Drain(13));
        Assert.Empty(factory.ForPanorama().Drain(13 + 100));
        Assert.Empty(factory.ForSeat(1).Drain(13));
    }

    [Fact]
    public void IncrementalDrains_ConcatenateToTheWholeHistory_WithoutGapsOrDuplicates()
    {
        var source = new FakeStreamSource();
        var factory = new SessionStreamFactory(source);
        ISessionStream panorama = factory.ForPanorama();
        List<long> consumed = [];
        long cursor = 0;

        // C4：边追加边增量读，累计的 seq 必须是 1..N 各一次。
        for (int round = 0; round < 5; round++)
        {
            for (int index = 0; index < 3; index++)
            {
                source.Append(StreamTestData.Create(StreamEventKind.Discarded));
            }

            foreach (StreamFrame frame in panorama.Drain(cursor))
            {
                consumed.Add(frame.Seq);
                cursor = frame.Seq;
            }
        }

        Assert.Equal(15, source.Count);
        Assert.Equal([.. Enumerable.Range(1, 15).Select(value => (long)value)], consumed);
        Assert.Equal(consumed, panorama.GetFramesFrom(1).Select(frame => frame.Seq));
        Assert.Empty(panorama.Drain(cursor));
    }

    private static ISessionStream[] SixStreams(ISessionStreamFactory factory) =>
    [
        factory.ForSeat(0),
        factory.ForSeat(1),
        factory.ForSeat(2),
        factory.ForSeat(3),
        factory.ForSpectator(),
        factory.ForPanorama(),
    ];
}
