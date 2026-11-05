using Mahjong.Session;
using Mahjong.Session.Stream;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Stream;

/// <summary>
/// 录制接线与失败隔离：成功路径只收全景帧、<c>Complete</c> 拿 64 位小写 hex；<c>Write</c>/<c>Flush</c>/<c>Complete</c>
/// 任一抛异常都只停录并调一次 <c>Fail</c>，对局照常推进到 <see cref="GameSession.IsGameOver"/>，
/// <c>GameEnded</c> 仍是 37B 且 <c>replayId</c> 保持装配值。
/// 录制文件与 Trailer（含 <c>flags.bit0</c>）归 T-2；本层可观测的等价物是「<c>Fail</c> 被调用一次、<c>Complete</c> 未被接受」。
/// </summary>
[Collection("table-catalog")]
public sealed class RecorderFailureIsolationTests
{
    private const string FixedReplayId = "0123456789abcdef";

    private readonly TableCatalogFixture _fixture;

    public RecorderFailureIsolationTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void SuccessfulRecording_WritesPanoramaFramesOnly_AndCompletesWithStateHash()
    {
        var recorder = new FakeSessionRecorder();
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        session.AttachRecorder(recorder, FixedReplayId);
        Assert.Equal(FixedReplayId, session.ReplayId);

        session.Start();
        RunToGameOver(session);

        // C6：成功收尾只调一次 Complete，终态哈希是 64 位小写 hex 且与 StateHash 同值。
        Assert.True(session.IsGameOver);
        Assert.Equal(1, recorder.CompleteCalls);
        Assert.Equal(0, recorder.FailCalls);
        Assert.True(recorder.FlushCalls > 0, "录制期间一次 Flush 都没有。");
        Assert.Matches("^[0-9a-f]{64}$", recorder.CompletedHash);
        Assert.Equal(SessionTestSupport.Hash(session), recorder.CompletedHash);

        // C6：Write 只收全景帧，且逐帧与全景流一致（seq / tick / kind / 逐字节 payload）。
        ISessionStream panorama = session.Streams.ForPanorama();
        IReadOnlyList<StreamFrame> frames = panorama.GetFramesFrom(1);
        Assert.Equal(frames.Count, recorder.Frames.Count);
        Assert.Equal(panorama.LastSeq, recorder.Frames.Count);
        for (int index = 0; index < frames.Count; index++)
        {
            StreamFrame expected = frames[index];
            StreamFrame actual = recorder.Frames[index];
            Assert.Equal(expected.Seq, actual.Seq);
            Assert.Equal(expected.Tick, actual.Tick);
            Assert.Equal(expected.Kind, actual.Kind);
            Assert.Equal(expected.Payload.ToArray(), actual.Payload.ToArray());
            Assert.NotEqual(StreamEventKind.Batch, actual.Kind);
        }

        // C6：Body 含 0x18；录制收到的是真值手牌（不是座位降级后的 2B / -1）。
        StreamFrame gameEnded = Assert.Single(frames, frame => frame.Kind == StreamEventKind.GameEnded);
        Assert.Equal(StreamEventKind.GameEnded, recorder.Frames[^1].Kind);
        Assert.Equal((byte)0x18, BatchFramer.Encode([gameEnded])[BatchFramer.HeaderSize]);
        AssertGameEndedPayload(gameEnded, FixedReplayId);
        Assert.All(
            frames.Where(frame => frame.Kind == StreamEventKind.Deal),
            frame => Assert.Equal(13, SessionEventPayloadReader.ReadDeal(ToSessionEvent(frame)).TileIds.Length));
        Assert.All(
            frames.Where(frame => frame.Kind == StreamEventKind.Drew),
            frame => Assert.InRange(SessionEventPayloadReader.ReadDrew(ToSessionEvent(frame)).TileId, 1, 136));

        // C6：收尾顺序 EmitGameEnded → StateHash.Compute → Complete；GameEnded 的 Write 在 Complete 之前。
        Assert.Equal("Complete:" + recorder.CompletedHash, recorder.Calls[^1]);
        Assert.StartsWith("Write:", recorder.Calls[^2], StringComparison.Ordinal);
        Assert.Contains($":{(byte)StreamEventKind.GameEnded:X2}", recorder.Calls[^2], StringComparison.Ordinal);
    }

    [Fact]
    public void WriteFailure_StopsRecordingOnce_AndLeavesTheGameUntouched()
    {
        // 第 5 帧写入失败：前 4 帧已落，之后停录。
        var recorder = new FakeSessionRecorder
        {
            WriteFailure = new InvalidOperationException("注入的写入失败。"),
            WriteFailureAtFrame = 5,
        };
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        session.AttachRecorder(recorder, FixedReplayId);
        session.Start();

        RunToGameOver(session);

        // C6：只停录一次、只 Fail 一次，不再 Complete；Step 不抛异常、对局到终局。
        Assert.True(session.IsGameOver);
        Assert.Equal(1, recorder.FailCalls);
        Assert.Equal(0, recorder.CompleteCalls);
        Assert.Equal(4, recorder.Frames.Count);
        Assert.Equal(5, recorder.WriteCalls);
        Assert.False(string.IsNullOrWhiteSpace(recorder.FailReason));
        Assert.Contains(recorder.Calls, call => call.StartsWith("Fail:", StringComparison.Ordinal));
        Assert.Equal(FixedReplayId, session.ReplayId);

        // C6：对局未被录制失败改变 —— 与同 seed 未录制跑法的非 GameEnded 帧逐帧一致。
        IntegrationRun control = IntegrationSupport.RunFourBots(_fixture.Catalog, seed: 7);
        Assert.Equal(SerializedWithoutGameEnded(control.Events), SerializedWithoutGameEnded(session.Streams.ForPanorama()));

        // C6：GameEnded 仍产出 37B 且 replayId 为装配值。
        AssertGameEndedPayload(SingleGameEnded(session), FixedReplayId);
    }

    [Fact]
    public void FlushFailure_StopsRecordingOnce_AndLeavesTheGameUntouched()
    {
        var recorder = new FakeSessionRecorder { FlushFailure = new InvalidOperationException("注入的刷新失败。") };
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        session.AttachRecorder(recorder, FixedReplayId);
        session.Start();

        RunToGameOver(session);

        // C6：Flush 失败同样只停录一次；失败前写入的帧保留，之后不再写。
        Assert.True(session.IsGameOver);
        Assert.Equal(1, recorder.FailCalls);
        Assert.Equal(1, recorder.FlushCalls);
        Assert.Equal(0, recorder.CompleteCalls);
        Assert.Equal(recorder.Frames.Count, recorder.WriteCalls);
        Assert.True(recorder.Frames.Count >= 4, "启动事件的 4 帧应已写入。");
        Assert.Equal(FixedReplayId, session.ReplayId);
        AssertGameEndedPayload(SingleGameEnded(session), FixedReplayId);
    }

    [Fact]
    public void CompleteFailure_KeepsAssembledReplayIdAndThirtySevenByteGameEnded()
    {
        var recorder = new FakeSessionRecorder { CompleteFailure = new InvalidOperationException("注入的收尾失败。") };
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        session.AttachRecorder(recorder, FixedReplayId);
        session.Start();

        RunToGameOver(session);

        // C6：Complete 抛异常 → 转一次 Fail；Complete 收到过终态哈希，但未被接受为正常收尾。
        Assert.True(session.IsGameOver);
        Assert.Equal(1, recorder.CompleteCalls);
        Assert.Equal(1, recorder.FailCalls);
        Assert.Matches("^[0-9a-f]{64}$", recorder.CompletedHash);
        Assert.Equal(SessionTestSupport.Hash(session), recorder.CompletedHash);
        Assert.Equal(FixedReplayId, session.ReplayId);
        Assert.Contains(recorder.Calls, call => call.StartsWith("Fail:", StringComparison.Ordinal));

        // C6：帧仍全部写出，最后一帧是 37B 的 GameEnded（replayId = 装配值）。
        Assert.Equal(session.Streams.ForPanorama().LastSeq, recorder.Frames.Count);
        Assert.Equal(StreamEventKind.GameEnded, recorder.Frames[^1].Kind);
        AssertGameEndedPayload(recorder.Frames[^1], FixedReplayId);
    }

    [Fact]
    public void FailThatThrows_DoesNotEscapeTheGameLoop()
    {
        var recorder = new FakeSessionRecorder
        {
            WriteFailure = new InvalidOperationException("注入的写入失败。"),
            WriteFailureAtFrame = 3,
            ThrowOnFail = true,
        };
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        session.AttachRecorder(recorder, FixedReplayId);
        session.Start();

        RunToGameOver(session);

        // C6：Fail 自身再抛异常也被吞掉，对局仍到终局，37B 的 GameEnded 照常产出。
        Assert.True(session.IsGameOver);
        Assert.Equal(1, recorder.FailCalls);
        Assert.Equal(0, recorder.CompleteCalls);
        Assert.Equal(FixedReplayId, session.ReplayId);
        AssertGameEndedPayload(SingleGameEnded(session), FixedReplayId);
    }

    [Fact]
    public void AttachRecorder_ValidatesArgumentsAndIsOneShot()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        Assert.Equal(string.Empty, session.ReplayId);
        Assert.NotNull(session.Streams);

        var recorder = new FakeSessionRecorder();
        Assert.Throws<ArgumentNullException>(() => session.AttachRecorder(null!, FixedReplayId));
        Assert.Throws<ArgumentNullException>(() => session.AttachRecorder(recorder, null!));
        Assert.Equal(string.Empty, session.ReplayId);

        session.AttachRecorder(recorder, FixedReplayId);
        Assert.Equal(FixedReplayId, session.ReplayId);

        // C6：只在 Start 前一次；重复装配或 Start 后装配都拒绝。
        Assert.Throws<InvalidOperationException>(() => session.AttachRecorder(new FakeSessionRecorder(), FixedReplayId));

        GameSession started = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        started.Start();
        Assert.Throws<InvalidOperationException>(() => started.AttachRecorder(new FakeSessionRecorder(), FixedReplayId));
    }

    private static void RunToGameOver(GameSession session)
    {
        int steps = 0;
        while (!session.IsGameOver)
        {
            Assert.True(steps++ < IntegrationSupport.DefaultMaxSteps, "整场未在最大步数内结束，录制断言无法成立。");
            session.Step(session.Tick + 1);
        }
    }

    private static StreamFrame SingleGameEnded(GameSession session) =>
        Assert.Single(
            session.Streams.ForPanorama().GetFramesFrom(1).Where(frame => frame.Kind == StreamEventKind.GameEnded).ToArray());

    private static void AssertGameEndedPayload(StreamFrame frame, string expectedReplayId)
    {
        byte[] payload = frame.Payload.ToArray();

        // C6：4×i32(16) + ranking u8[4] + len(0x10) + 16 ASCII = 37B；前缀是唯一判据。
        Assert.Equal(37, payload.Length);
        Assert.Equal((byte)0x10, payload[20]);

        GameEndedPayload decoded = SessionEventPayloadReader.ReadGameEnded(ToSessionEvent(frame));
        Assert.Equal(expectedReplayId, decoded.ReplayId);
        Assert.Equal(4, decoded.TotalScores.Length);
        Assert.Equal(4, decoded.Ranking.Length);
    }

    private static SessionEvent ToSessionEvent(StreamFrame frame) =>
        new(frame.Seq, frame.Tick, StreamKindMap.ToSession(frame.Kind), frame.Payload);

    // 两域种类数值不同（本地 1..13 / 流层 0x03/0x04/0x10..0x1A），逐帧比对用种类名归一。
    private static string[] SerializedWithoutGameEnded(IEnumerable<SessionEvent> events) =>
        [.. events
            .Where(sessionEvent => sessionEvent.Kind != SessionEventKind.GameEnded)
            .Select(sessionEvent =>
                $"{sessionEvent.Seq}|{sessionEvent.Tick}|{sessionEvent.Kind}|{Convert.ToHexString(sessionEvent.Payload.Span)}")];

    private static string[] SerializedWithoutGameEnded(ISessionStream stream) =>
        [.. stream
            .GetFramesFrom(1)
            .Where(frame => frame.Kind != StreamEventKind.GameEnded)
            .Select(frame =>
                $"{frame.Seq}|{frame.Tick}|{frame.Kind}|{Convert.ToHexString(frame.Payload.Span)}")];
}