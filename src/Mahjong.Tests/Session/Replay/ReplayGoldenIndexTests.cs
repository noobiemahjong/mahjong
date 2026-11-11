using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Stream;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 断言 4：Index 解码对齐——8 项 winnerSeat 与 scoreDelta 等于该局 RoundEnded 的解码值
/// （流局 -1、四座和 0），startTick 等于第 n 局 RoundStarted 的顶层帧号。
/// 解码统一走 <see cref="SessionEventPayloadReader"/>，不手写二进制解析。
/// </summary>
public sealed class ReplayGoldenIndexTests
{
    [Fact]
    public void Index_DecodedRoundFields_MatchRoundStartedAndRoundEndedFrames()
    {
        using ReplaySource source = ReplayGoldenFixture.Open();
        Assert.Equal(ReplayGoldenFixture.RoundCount, source.Rounds.Count);

        List<ReplayFrame> started = [];
        List<ReplayFrame> ended = [];
        foreach (ReplayFrame frame in source.Frames)
        {
            if (frame.Kind == StreamEventKind.RoundStarted)
            {
                started.Add(frame);
            }
            else if (frame.Kind == StreamEventKind.RoundEnded)
            {
                ended.Add(frame);
            }
        }

        Assert.Equal(ReplayGoldenFixture.RoundCount, started.Count);
        Assert.Equal(ReplayGoldenFixture.RoundCount, ended.Count);

        for (int index = 0; index < ReplayGoldenFixture.RoundCount; index++)
        {
            ReplayRound round = source.Rounds[index];
            Assert.Equal((byte)(index + 1), round.RoundNo);
            Assert.Equal(ReplayGoldenFixture.StartTicks[index], round.StartTick);
            Assert.Equal(round.StartTick, started[index].FrameIndex);

            RoundStartedPayload startedPayload =
                SessionEventPayloadReader.ReadRoundStarted(ToSessionEvent(started[index]));
            Assert.Equal(round.RoundNo, startedPayload.RoundNo);

            RoundEndedPayload endedPayload =
                SessionEventPayloadReader.ReadRoundEnded(ToSessionEvent(ended[index]));
            Assert.Equal(round.WinnerSeat, endedPayload.WinnerSeat);
            Assert.Equal(round.ScoreDelta, endedPayload.ScoreDelta);
            Assert.Equal(ReplayGoldenFixture.ScoreDeltas[index], round.ScoreDelta);
            Assert.Equal(0, endedPayload.ScoreDelta.Sum());
            if (round.WinnerSeat == -1)
            {
                Assert.All(round.ScoreDelta, delta => Assert.Equal(0, delta));
            }
        }

        Assert.Equal(
            ReplayGoldenFixture.WinnerSeats,
            source.Rounds.Select(round => round.WinnerSeat).ToArray());

        // 全零相等的假证据排除：8 局里恰有 1 局非流局，且存在非零 scoreDelta。
        Assert.Equal(1, source.Rounds.Count(round => round.WinnerSeat != -1));
        Assert.Contains(source.Rounds, round => round.ScoreDelta.Any(delta => delta != 0));
    }

    /// <summary>
    /// 把回放帧还原成会话事件：两域事件种类数值不同，映射只走 <c>StreamKindMap</c>；
    /// Seq 与 Tick 不参与 payload 解码，取帧号占位。
    /// </summary>
    /// <param name="frame">回放展开帧。</param>
    /// <returns>种类与 payload 对齐的会话事件。</returns>
    private static SessionEvent ToSessionEvent(ReplayFrame frame) =>
        new(0, frame.FrameIndex, StreamKindMap.ToSession(frame.Kind), frame.Payload);
}
