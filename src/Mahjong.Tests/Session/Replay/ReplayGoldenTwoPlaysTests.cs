using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// C8：两次独立重放结果一致——两个独立 <see cref="ReplaySource"/> 各自解码同一金标文件，
/// 逐条比对 <see cref="ReplayFrame"/> 且分别驱动全景镜像得到完全一致的终态公开视图哈希。
/// </summary>
public sealed class ReplayGoldenTwoPlaysTests
{
    [Fact]
    public void TwoPlays_ProduceIdenticalFramesAndMirrorFinalHash()
    {
        using ReplaySource first = ReplayGoldenFixture.Open();
        IReadOnlyList<ReplayFrame> playOne = first.SeekToFrame(first.LastPlayableFrame);
        using ReplaySource second = ReplayGoldenFixture.Open();
        IReadOnlyList<ReplayFrame> playTwo = second.SeekToFrame(second.LastPlayableFrame);

        Assert.NotSame(first, second);
        Assert.False(ReferenceEquals(playOne, playTwo));
        Assert.Equal(ReplayGoldenFixture.ExpandedFrameCount, playOne.Count);
        Assert.Equal(ReplayGoldenFixture.LastFrameIndex, first.LastPlayableFrame);
        Assert.Equal(ReplayGoldenFixture.LastFrameIndex, playOne[^1].FrameIndex);
        Assert.Equal(playOne, playTwo);
        Assert.Contains(playOne.GroupBy(frame => frame.FrameIndex), group => group.Count() > 1);

        string hashOne = RunMirrorReplay(playOne, first.TickRate);
        string hashTwo = RunMirrorReplay(playTwo, second.TickRate);
        Assert.Equal(ReplayGoldenFixture.FinalStateHash, hashOne);
        Assert.Equal(hashOne, hashTwo);
    }

    private static string RunMirrorReplay(IReadOnlyList<ReplayFrame> frames, int tickRate)
    {
        var channel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        var sink = new DetachablePresentationSink(NullPresentationSink.Instance);
        IsomorphicGameSession mirror = IsomorphicSessionFactory.CreateMirror(
            new SessionConfig(null, GameState.PlayerCount, tickRate),
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            channel,
            presentation: sink);
        mirror.Start();
        for (int index = 0; index < frames.Count; index++)
        {
            channel.Enqueue(frames[index].Record);
        }

        new MirrorCatchupRunner(mirror, channel, sink).RunToCompletion();
        Assert.True(mirror.IsGameOver);
        return StateHash.ComputePublicView(mirror.State, SyncStreamViewer.PanoramaSeat);
    }
}
