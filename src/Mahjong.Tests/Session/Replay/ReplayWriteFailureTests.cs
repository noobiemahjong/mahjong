using Mahjong.Core.Content.Tables;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Stream;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 录制失败三路径（D-M1-13）：打开失败不装配、写失败停录并留 <c>flags.bit0 = 0</c> 或截断文件、
/// 关闭段失败留下不可读文件。三路都不阻断对局：会话照常推进到 <see cref="GameSession.IsGameOver"/>，
/// <c>GameEnded.replayId</c> 保持装配值（未装配为空串，21B；装配后 16 hex，37B）。
/// </summary>
[Collection("table-catalog")]
public sealed class ReplayWriteFailureTests
{
    private readonly TableCatalogFixture _fixture;

    public ReplayWriteFailureTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void OpenFailure_DoesNotAttachRecorderAndGameEndedStays21Bytes()
    {
        using ReplayTempDirectory temp = new();
        string occupied = temp.Write("occupied.mjr", [0x00]);

        Assert.Throws<IOException>(() => ReplayWriter.Create(occupied, ReplayTestData.Header()));
        Assert.Equal(new byte[] { 0x00 }, File.ReadAllBytes(occupied));

        GameSession session = LocalSessionFactory.CreateFourBots(SessionTestSupport.Content, _fixture.Catalog, 7);
        IntegrationRun run = RunToGameOver(session);

        Assert.True(run.GameOver);
        Assert.Equal(string.Empty, session.ReplayId);

        SessionEvent gameEnded = Assert.Single(run.Events, sessionEvent => sessionEvent.Kind == SessionEventKind.GameEnded);
        Assert.Equal(21, gameEnded.Payload.Length);
        Assert.Equal(string.Empty, SessionEventPayloadReader.ReadGameEnded(gameEnded).ReplayId);
        Assert.Equal(new[] { occupied }, Directory.GetFiles(temp.Root));
    }

    [Fact]
    public void WriteFailure_StopsRecordingAndLeavesIncompleteTrailer()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("write-failure.mjr");
        FakeFileSink sink = new(path) { FailAtWrite = 2 };
        ReplayRecorder recorder = new(sink, ReplayTestData.Header());
        GameSession session = LocalSessionFactory.CreateFourBots(
            SessionTestSupport.Content,
            _fixture.Catalog,
            7,
            10,
            recorder,
            ReplayTestData.ReplayId);

        Assert.Equal(ReplayTestData.ReplayId, session.ReplayId);

        using (recorder)
        {
            IntegrationRun run = RunToGameOver(session);

            Assert.True(run.GameOver);
            Assert.True(recorder.IsFailed);
            Assert.Equal(ReplayTestData.ReplayId, session.ReplayId);

            SessionEvent gameEnded = Assert.Single(run.Events, sessionEvent => sessionEvent.Kind == SessionEventKind.GameEnded);
            Assert.Equal(37, gameEnded.Payload.Length);
            Assert.Equal(ReplayTestData.ReplayId, SessionEventPayloadReader.ReadGameEnded(gameEnded).ReplayId);

            int writesAtFailure = sink.WriteCalls;
            recorder.Write(ReplayTestData.Frame(999, 999, StreamEventKind.HorseRevealed, ReplayTestData.HorseRevealedPayload(0, 1)));
            recorder.Flush();
            Assert.Equal(writesAtFailure, sink.WriteCalls);
        }

        // 有文件：失败收尾仍写 Trailer，flags.bit0 = 0、终态哈希全 0、Index 等式成立。
        byte[] file = File.ReadAllBytes(path);
        (long indexOffset, int indexLength, int frameCount, byte flags) = ReplayTestData.ReadTrailer(file);
        Assert.Equal(0, flags);
        Assert.Equal(0, frameCount);
        Assert.Equal(81, file.Length - (int)(indexOffset + indexLength));
        Assert.Equal(new byte[32], file[(file.Length - 81 + 16)..(file.Length - 81 + 48)]);

        // 写失败留下的是结构合法的未完成回放：Open 成功即证明 sha256Body 只覆盖实际写出的 Body 字节，
        // 失败批既不计数也不进 Index；IsCompleted 取 Trailer 的 flags.bit0 = 0。
        using ReplayReader reader = ReplayReader.Open(path);
        Assert.False(reader.IsCompleted);
        Assert.Equal(0, reader.FrameCount);
        Assert.Empty(reader.Rounds);
        Assert.Equal(new byte[32], reader.FinalStateHash.ToArray());
    }

    [Fact]
    public void WriteFailure_WhenFailedBatchCarriesRoundStarted_LeavesNoIndexEntry()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("write-failure-round.mjr");
        FakeFileSink sink = new(path) { FailAtWrite = 3 };
        using ReplayWriter writer = ReplayWriter.Create(sink, ReplayTestData.Header());

        writer.Append(ReplayTestData.Frame(1, 0, StreamEventKind.SeatStateChanged, ReplayTestData.SeatStateChangedPayload(0, 1)));
        writer.Append(ReplayTestData.Frame(2, 1, StreamEventKind.TurnStarted, ReplayTestData.TurnStartedPayload(0, 600)));
        writer.Append(ReplayTestData.Frame(3, 1, StreamEventKind.RoundStarted, ReplayTestData.RoundStartedPayload()));

        // 第 3 次写出（tick 1 的批，含 RoundStarted）失败：该批在写盘前已摘出队列，
        // 因此既不计帧数也不产生 Index 项，收尾按实际写出的字节继续写 Index 与 Trailer。
        Assert.Throws<IOException>(() => writer.Append(
            ReplayTestData.Frame(4, 2, StreamEventKind.TurnStarted, ReplayTestData.TurnStartedPayload(1, 1200))));
        writer.Abort("注入的写入失败。");

        byte[] file = File.ReadAllBytes(path);
        (long indexOffset, int indexLength, int frameCount, byte flags) = ReplayTestData.ReadTrailer(file);
        Assert.Equal(1, frameCount);
        Assert.Equal(0, flags);
        Assert.Equal(ReplayFormat.IndexFixedSize, indexLength);
        Assert.Equal(81, file.Length - (int)(indexOffset + indexLength));
        Assert.Single(ReplayTestData.BodyFrameOffsets(file, ReplayTestData.SinglePlayerHeaderLength, (int)indexOffset));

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
        GameSession session = LocalSessionFactory.CreateFourBots(
            SessionTestSupport.Content,
            _fixture.Catalog,
            7,
            10,
            recorder,
            ReplayTestData.ReplayId);

        using (recorder)
        {
            IntegrationRun run = RunToGameOver(session);

            Assert.True(run.GameOver);
            Assert.True(recorder.IsFailed);
            Assert.Equal(ReplayTestData.ReplayId, session.ReplayId);

            SessionEvent gameEnded = Assert.Single(run.Events, sessionEvent => sessionEvent.Kind == SessionEventKind.GameEnded);
            Assert.Equal(37, gameEnded.Payload.Length);
        }

        byte[] file = File.ReadAllBytes(path);
        Assert.Equal(ReplayTestData.SinglePlayerHeaderLength, file.Length);

        ReplayFormatException exception = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));
        Assert.Equal(ReplayErrorKind.Truncated, exception.Kind);
        Assert.Contains("offset=", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CloseFailure_WhenSinkFailsOnIndexWrite_LeavesCorruptFile()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("close-failure.mjr");
        FakeFileSink sink = new(path) { FailOnIndexWrite = true };
        ReplayRecorder recorder = new(sink, ReplayTestData.Header());
        GameSession session = LocalSessionFactory.CreateFourBots(
            SessionTestSupport.Content,
            _fixture.Catalog,
            7,
            10,
            recorder,
            ReplayTestData.ReplayId);

        using (recorder)
        {
            IntegrationRun run = RunToGameOver(session);

            Assert.True(run.GameOver);
            Assert.True(recorder.IsFailed);
            Assert.Equal(ReplayTestData.ReplayId, session.ReplayId);

            SessionEvent gameEnded = Assert.Single(run.Events, sessionEvent => sessionEvent.Kind == SessionEventKind.GameEnded);
            Assert.Equal(37, gameEnded.Payload.Length);
        }

        byte[] file = File.ReadAllBytes(path);
        Assert.True(file.Length > ReplayTestData.SinglePlayerHeaderLength, "关闭段失败应留下 Header 之后的 Body 字节。");

        // 关闭段失败不保证 Trailer 已写：只断言读侧按「损坏」拒读，不断言可读 flags。
        ReplayFormatException exception = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));
        Assert.Contains("offset=", exception.Message, StringComparison.Ordinal);
    }

    private IntegrationRun RunToGameOver(GameSession session)
    {
        IntegrationDriver driver = new(session, SessionTestSupport.CreateVerifier(_fixture.Catalog), IntegrationSupport.FullViewSeat);
        driver.Start();
        Assert.True(driver.RunToGameOver(), "四 Bot 会话必须在最大步数内产出 GameEnded。");
        return driver.ToRun();
    }
}
