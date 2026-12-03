using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// C4 录制失败隔离三路径：打开失败不装配、写失败停录并留 <c>flags.bit0 = 0</c> 或截断文件、
/// 关闭段失败留下不可读文件。三路均不阻断同构 <see cref="IsomorphicGameSession"/> 跑完 8 局。
/// </summary>
[Collection("table-catalog")]
public sealed class ReplayWriteFailureTests
{
    private const int MaxSteps = 200_000;
    private readonly TableCatalogFixture _fixture;

    public ReplayWriteFailureTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void OpenFailure_DoesNotAttachRecorderAndSessionFinishesNormally()
    {
        using ReplayTempDirectory temp = new();
        string occupied = temp.Write("occupied.mjr", [0x00]);

        Assert.Throws<IOException>(() => ReplayWriter.Create(occupied, ReplayTestData.Header()));
        Assert.Equal(new byte[] { 0x00 }, File.ReadAllBytes(occupied));

        IsomorphicGameSession session = IsomorphicSessionFactory.CreateFourBots(
            SessionTestSupport.Content,
            _fixture.Catalog,
            7);
        RunToGameOver(session);

        Assert.True(session.IsGameOver);
        Assert.Equal(string.Empty, session.ReplayId);
        Assert.Equal(8, session.RoundResults.Count);
        Assert.Equal(new[] { occupied }, Directory.GetFiles(temp.Root));
    }

    [Fact]
    public void WriteFailure_StopsRecordingAndLeavesIncompleteTrailer()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("write-failure.mjr");
        FakeFileSink sink = new(path) { FailAtWrite = 2 };
        ReplayRecorder recorder = new(sink, ReplayTestData.Header());
        IsomorphicGameSession session = IsomorphicSessionFactory.CreateFourBots(
            SessionTestSupport.Content,
            _fixture.Catalog,
            7,
            10,
            replayId: ReplayTestData.ReplayId,
            recorder: recorder);

        Assert.Equal(ReplayTestData.ReplayId, session.ReplayId);

        using (recorder)
        {
            RunToGameOver(session);

            Assert.True(session.IsGameOver);
            Assert.True(recorder.IsFailed);
            Assert.Equal(8, session.RoundResults.Count);

            int writesAtFailure = sink.WriteCalls;
            recorder.Write(999, ReplayTestData.SyncSeatState(999, 0, SeatState.Bot));
            recorder.Flush();
            Assert.Equal(writesAtFailure, sink.WriteCalls);
        }

        byte[] file = File.ReadAllBytes(path);
        (long indexOffset, int indexLength, int frameCount, byte flags) = ReplayTestData.ReadTrailer(file);
        Assert.Equal(0, flags);
        Assert.Equal(0, frameCount);
        Assert.Equal(81, file.Length - (int)(indexOffset + indexLength));
        Assert.Equal(new byte[32], file[(file.Length - 81 + 16)..(file.Length - 81 + 48)]);

        using ReplayReader reader = ReplayReader.Open(path);
        Assert.False(reader.IsCompleted);
        Assert.Equal(0, reader.FrameCount);
        Assert.Empty(reader.Rounds);
        Assert.Equal(new byte[32], reader.FinalStateHash.ToArray());
    }

    [Fact]
    public void WriteFailure_WhenFailedBatchCarriesRoundStart_LeavesNoIndexEntry()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("write-failure-round.mjr");
        FakeFileSink sink = new(path) { FailAtWrite = 3 };
        using ReplayWriter writer = ReplayWriter.Create(sink, ReplayTestData.Header());

        writer.Append(0, ReplayTestData.SyncSeatState(1, 0, SeatState.Online));
        writer.MarkRoundStarted(1, 1);
        writer.Append(1, ReplayTestData.SyncBanker(2, 0, 1));

        Assert.Throws<IOException>(() => writer.Append(2, ReplayTestData.SyncSeatState(3, 1, SeatState.Bot)));
        writer.Abort("注入的写入失败。");

        byte[] file = File.ReadAllBytes(path);
        (long indexOffset, int indexLength, int frameCount, byte flags) = ReplayTestData.ReadTrailer(file);
        Assert.Equal(1, frameCount);
        Assert.Equal(0, flags);
        Assert.Equal(ReplayFormat.IndexFixedSize, indexLength);
        Assert.Equal(81, file.Length - (int)(indexOffset + indexLength));

        using ReplayReader reader = ReplayReader.Open(path);
        Assert.False(reader.IsCompleted);
        Assert.Equal(1, reader.FrameCount);
        Assert.Empty(reader.Rounds);
    }

    [Fact]
    public void WriteFailure_WithPermanentSinkFailure_LeavesNoTrailerAndReaderReportsCorruption()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("write-failure-permanent.mjr");
        FakeFileSink sink = new(path) { FailFromWrite = 2 };
        ReplayRecorder recorder = new(sink, ReplayTestData.Header());
        IsomorphicGameSession session = IsomorphicSessionFactory.CreateFourBots(
            SessionTestSupport.Content,
            _fixture.Catalog,
            7,
            10,
            replayId: ReplayTestData.ReplayId,
            recorder: recorder);

        using (recorder)
        {
            RunToGameOver(session);

            Assert.True(session.IsGameOver);
            Assert.True(recorder.IsFailed);
            Assert.Equal(8, session.RoundResults.Count);
        }

        byte[] file = File.ReadAllBytes(path);
        Assert.Equal(ReplayTestData.SinglePlayerHeaderLength, file.Length);

        ReplayFormatException exception = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));
        Assert.Equal(ReplayErrorKind.Truncated, exception.Kind);
    }

    [Fact]
    public void CloseFailure_WhenSinkFailsOnIndexWrite_LeavesCorruptFileWithoutInterruptingSession()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("close-failure.mjr");
        FakeFileSink sink = new(path) { FailOnIndexWrite = true };
        ReplayRecorder recorder = new(sink, ReplayTestData.Header());
        IsomorphicGameSession session = IsomorphicSessionFactory.CreateFourBots(
            SessionTestSupport.Content,
            _fixture.Catalog,
            7,
            10,
            replayId: ReplayTestData.ReplayId,
            recorder: recorder);

        using (recorder)
        {
            RunToGameOver(session);

            Assert.True(session.IsGameOver);
            Assert.True(recorder.IsFailed);
            Assert.Equal(8, session.RoundResults.Count);
        }

        byte[] file = File.ReadAllBytes(path);
        Assert.True(file.Length > ReplayTestData.SinglePlayerHeaderLength);
        Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));
    }

    private static void RunToGameOver(IsomorphicGameSession session)
    {
        session.Start();
        int steps = 0;
        while (!session.IsGameOver)
        {
            Assert.True(steps < MaxSteps, "四 Bot 同构会话未在最大步数内终局。");
            session.Step(session.Tick + 1);
            steps++;
        }
    }
}
