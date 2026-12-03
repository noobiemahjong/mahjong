using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// Index 解码对齐：8 局元数据（局号、startTick、赢家与净变化）与全景镜像重放产生的 8 局 <see cref="RoundResult"/> 逐局一致。
/// </summary>
public sealed class ReplayGoldenIndexTests
{
    [Fact]
    public void Index_RoundFields_MatchMirrorReplayRoundResults()
    {
        using ReplaySource source = ReplayGoldenFixture.Open();
        Assert.Equal(ReplayGoldenFixture.RoundCount, source.Rounds.Count);

        var channel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        var sink = new DetachablePresentationSink(NullPresentationSink.Instance);
        IsomorphicGameSession mirror = IsomorphicSessionFactory.CreateMirror(
            new SessionConfig(null, GameState.PlayerCount, source.TickRate),
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            channel,
            presentation: sink);
        mirror.Start();
        foreach (ReplayFrame frame in source.Frames)
        {
            channel.Enqueue(frame.Record);
        }

        new MirrorCatchupRunner(mirror, channel, sink).RunToCompletion();
        Assert.Equal(ReplayGoldenFixture.RoundCount, mirror.RoundResults.Count);

        for (int index = 0; index < ReplayGoldenFixture.RoundCount; index++)
        {
            ReplayRound round = source.Rounds[index];
            RoundResult actual = mirror.RoundResults[index];
            sbyte expectedWinner = actual.IsDraw ? (sbyte)-1 : (sbyte)actual.WinnerSeat;

            Assert.Equal((byte)(index + 1), round.RoundNo);
            Assert.Equal(ReplayGoldenFixture.StartTicks[index], round.StartTick);
            Assert.Equal(expectedWinner, round.WinnerSeat);
            Assert.Equal(ReplayGoldenFixture.WinnerSeats[index], round.WinnerSeat);
            Assert.Equal(ReplayGoldenFixture.ScoreDeltas[index], round.ScoreDelta);
            Assert.Equal(0, round.ScoreDelta.Sum());
            for (int seat = 0; seat < GameState.PlayerCount; seat++)
            {
                Assert.Equal(actual.ScoreDelta[seat], round.ScoreDelta[seat]);
            }
        }

        Assert.Equal(1, source.Rounds.Count(round => round.WinnerSeat != -1));
        Assert.Contains(source.Rounds, round => round.ScoreDelta.Any(delta => delta != 0));
    }
}
