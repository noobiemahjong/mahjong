using Mahjong.Core.Content.Tables;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Stream;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Session.Stream;

/// <summary>
/// 保留与隔离：六个流实例整场保留（含 8 局）、<c>LastSeq</c> 只增不减、会话间不共享实例与 seq、
/// 流层整场在内存里且没有磁盘 spool 入口。
/// </summary>
[Collection("table-catalog")]
public sealed class StreamRetentionTests
{
    private readonly TableCatalogFixture _fixture;

    public StreamRetentionTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void SixStreams_RetainTheWholeEightRoundGame()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        session.Start();
        long previous = session.Streams.ForPanorama().LastSeq;
        int steps = 0;

        // 整场只 Step，不 DrainEvents：历史完整性不依赖任何 viewer 游标。
        while (!session.IsGameOver)
        {
            Assert.True(steps++ < IntegrationSupport.DefaultMaxSteps, "整场未在最大步数内结束，保留断言无法成立。");
            session.Step(session.Tick + 1);
            long current = session.Streams.ForPanorama().LastSeq;
            Assert.True(current >= previous, $"LastSeq 倒退：{previous} → {current}。");
            previous = current;
        }

        ISessionStreamFactory factory = session.Streams;
        ISessionStream panorama = factory.ForPanorama();
        long total = panorama.LastSeq;
        Assert.True(total > 100, $"整场帧数 {total} 过少，保留断言可能空转。");

        // C9：整场覆盖 8 局 —— 8 条 RoundStarted、8 条 RoundEnded、1 条 GameEnded。
        IReadOnlyList<StreamFrame> all = panorama.GetFramesFrom(1);
        Assert.Equal(8, all.Count(frame => frame.Kind == StreamEventKind.RoundStarted));
        Assert.Equal(8, all.Count(frame => frame.Kind == StreamEventKind.RoundEnded));
        Assert.Single(all, frame => frame.Kind == StreamEventKind.GameEnded);

        // C9/C11：六条流都保留了整场帧；请求帧只投目标座与全景，故其余流的帧是全景的子序列
        // （seq 不改号、不复用，唯一缺失是发给他人的请求打开帧）。
        ISessionStream[] streams = SixStreams(factory);
        Assert.Equal(6, streams.Length);
        for (int streamIndex = 0; streamIndex < streams.Length; streamIndex++)
        {
            ISessionStream stream = streams[streamIndex];
            Assert.Equal(total, stream.LastSeq);
            StreamFrame[] expected =
            [
                .. all.Where(frame => frame.Kind != StreamEventKind.RequestOpened
                    || stream.Visibility.CanSeeRequestOpened(RequestSeatOf(frame))),
            ];
            IReadOnlyList<StreamFrame> frames = stream.GetFramesFrom(1);
            Assert.Equal(expected.Select(frame => frame.Seq), frames.Select(frame => frame.Seq));
            Assert.Equal(expected.Select(frame => frame.Kind), frames.Select(frame => frame.Kind));
            for (int index = 0; index < frames.Count; index++)
            {
                Assert.Equal(expected[index].Tick, frames[index].Tick);
            }
        }

        // C4/C11：身份盲观战零请求帧；座位流只有自己座位的请求帧；全景持有全部请求帧。
        int requestTotal = all.Count(frame => frame.Kind == StreamEventKind.RequestOpened);
        Assert.True(requestTotal > 0, "整场没有请求帧，C11 断言可能空转。");
        Assert.DoesNotContain(
            factory.ForSpectator().GetFramesFrom(1),
            frame => frame.Kind == StreamEventKind.RequestOpened);
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            StreamFrame[] requests =
            [
                .. factory.ForSeat(seat).GetFramesFrom(1)
                    .Where(frame => frame.Kind == StreamEventKind.RequestOpened),
            ];
            Assert.NotEmpty(requests);
            Assert.All(requests, frame => Assert.Equal(seat, RequestSeatOf(frame)));
        }

        // C9：整场重放两次结果一致（只读快照、不破坏缓存）。
        Assert.Equal(total, factory.ForPanorama().GetFramesFrom(1).Count);
        Assert.Equal(total, factory.ForPanorama().Drain(0).Count);
    }

    [Fact]
    public void TwoSessions_DoNotShareStreamInstancesOrSeq()
    {
        GameSession first = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 101);
        GameSession second = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 202);

        // C9：流实例随会话装配，不跨会话共享。
        Assert.NotSame(first.Streams, second.Streams);
        for (byte seat = 0; seat < 4; seat++)
        {
            Assert.NotSame(first.Streams.ForSeat(seat), second.Streams.ForSeat(seat));
        }

        Assert.NotSame(first.Streams.ForSpectator(), second.Streams.ForSpectator());
        Assert.NotSame(first.Streams.ForPanorama(), second.Streams.ForPanorama());

        first.Start();
        second.Start();
        Assert.Equal(4L, first.Streams.ForPanorama().LastSeq);
        Assert.Equal(4L, second.Streams.ForPanorama().LastSeq);

        first.Step(first.Tick + 1);
        first.Step(first.Tick + 1);
        long firstSeq = first.Streams.ForPanorama().LastSeq;
        Assert.True(firstSeq > 4, "第一会话推进两 tick 后仍只有启动事件。");

        // C9：一个会话推进不影响另一个会话的缓存与 seq。
        Assert.Equal(4L, second.Streams.ForPanorama().LastSeq);
        second.Step(second.Tick + 1);
        Assert.Equal(firstSeq, first.Streams.ForPanorama().LastSeq);

        // 两会话各自从 seq 1 起，互不续号。
        Assert.Equal(1L, first.Streams.ForPanorama().GetFramesFrom(1)[0].Seq);
        Assert.Equal(1L, second.Streams.ForPanorama().GetFramesFrom(1)[0].Seq);
        Assert.Equal(1L, first.Streams.ForSeat(1).GetFramesFrom(1)[0].Seq);
    }

    [Fact]
    public void StreamSources_HaveNoDiskSpoolPath()
    {
        string directory = Path.Combine(RepoPaths.Root, "src", "Mahjong.Session", "Stream");
        string[] files = Directory.GetFiles(directory, "*.cs", SearchOption.TopDirectoryOnly);

        Assert.True(files.Length >= 14, $"Stream 源码文件数 {files.Length}，少于预期 14，扫描可能没覆盖真实源码。");
        Assert.Contains(files, path => Path.GetFileName(path) == "SessionStream.cs");
        Assert.Contains(files, path => Path.GetFileName(path) == "BatchFramer.cs");

        string[] forbidden =
        [
            "System.IO",
            "FileStream",
            "StreamWriter",
            "MemoryMappedFile",
            "File.",
            "Directory.",
            "FileInfo",
        ];
        List<string> offenders = [];
        foreach (string path in files)
        {
            string source = File.ReadAllText(path);
            Assert.False(string.IsNullOrWhiteSpace(source), $"{Path.GetFileName(path)} 内容为空。");
            foreach (string token in forbidden)
            {
                if (source.Contains(token, StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetFileName(path)}: {token}");
                }
            }
        }

        // C9：流层整场保留在内存，没有磁盘 spool 入口。
        Assert.Empty(offenders);
    }

    /// <summary>请求打开帧的 payload 第 9 字节是请求座位（布局：requestId 8B + seat u8 + …）。</summary>
    private static byte RequestSeatOf(StreamFrame frame) => frame.Payload.Span[8];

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
