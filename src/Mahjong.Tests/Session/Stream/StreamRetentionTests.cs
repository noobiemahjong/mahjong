using Mahjong.Core.Content.Tables;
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

        // C9：六条流都保留了整场帧，seq 从 1 连续到 LastSeq。
        ISessionStream[] streams = SixStreams(factory);
        Assert.Equal(6, streams.Length);
        for (int streamIndex = 0; streamIndex < streams.Length; streamIndex++)
        {
            ISessionStream stream = streams[streamIndex];
            Assert.Equal(total, stream.LastSeq);
            IReadOnlyList<StreamFrame> frames = stream.GetFramesFrom(1);
            Assert.Equal(total, frames.Count);
            for (int index = 0; index < frames.Count; index++)
            {
                Assert.Equal(index + 1L, frames[index].Seq);
            }
        }

        // C9：整场覆盖 8 局 —— 8 条 RoundStarted、8 条 RoundEnded、1 条 GameEnded。
        IReadOnlyList<StreamFrame> all = panorama.GetFramesFrom(1);
        Assert.Equal(8, all.Count(frame => frame.Kind == StreamEventKind.RoundStarted));
        Assert.Equal(8, all.Count(frame => frame.Kind == StreamEventKind.RoundEnded));
        Assert.Single(all, frame => frame.Kind == StreamEventKind.GameEnded);

        // C4/C9：座位流与观战流逐帧同 seq，载荷只在三条手牌类上按策略不同。
        Assert.Equal(all.Select(frame => frame.Seq), factory.ForSeat(0).GetFramesFrom(1).Select(frame => frame.Seq));
        Assert.Equal(all.Select(frame => frame.Seq), factory.ForSeat(3).GetFramesFrom(1).Select(frame => frame.Seq));
        Assert.Equal(all.Select(frame => frame.Seq), factory.ForSpectator().GetFramesFrom(1).Select(frame => frame.Seq));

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
