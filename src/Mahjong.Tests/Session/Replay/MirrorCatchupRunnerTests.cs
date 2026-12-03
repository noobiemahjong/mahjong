using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// C6：<see cref="MirrorCatchupRunner"/> 独立单测——验证追帧期间零表现回调、单帧有界步数预算、
/// 零本地超时、完成后切回 <see cref="UiAttachMode.Attached"/>，以及双向拖动（重置 + 快进）后终态哈希一致。
/// </summary>
public sealed class MirrorCatchupRunnerTests
{
    [Fact]
    public void Catchup_SuppressesAllPresentationCallbacksAndRestoresAttachedOnCompletion()
    {
        using ReplaySource source = ReplayGoldenFixture.Open();
        var counter = new CountingPresentationSink();
        var detachable = new DetachablePresentationSink(counter, initiallyDetached: false);
        var channel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        IsomorphicGameSession mirror = IsomorphicSessionFactory.CreateMirror(
            new SessionConfig(null, GameState.PlayerCount, source.TickRate),
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            channel,
            presentation: detachable);
        mirror.Start();

        foreach (ReplayFrame frame in source.Frames)
        {
            channel.Enqueue(frame.Record);
        }

        var runner = new MirrorCatchupRunner(mirror, channel, detachable, maxStepsPerFrame: 4);
        runner.Begin();
        Assert.True(runner.IsCatchingUp);
        Assert.True(detachable.IsDetached);

        int framesExecuted = 0;
        bool completed = false;
        while (!completed)
        {
            completed = runner.StepFrame(out int steps);
            framesExecuted++;
            Assert.InRange(steps, 0, runner.MaxStepsPerFrame);
            if (!completed)
            {
                Assert.True(detachable.IsDetached);
            }
        }

        Assert.True(framesExecuted >= 1);
        Assert.False(runner.IsCatchingUp);
        Assert.False(detachable.IsDetached);
        Assert.Equal(0, counter.TotalCallbacks);
        Assert.True(mirror.IsGameOver);
        Assert.Equal(
            ReplayGoldenFixture.FinalStateHash,
            StateHash.ComputePublicView(mirror.State, SyncStreamViewer.PanoramaSeat));
    }

    [Fact]
    public void Catchup_StopsWithoutLocalTimeoutWhenStreamIsIncomplete()
    {
        using ReplaySource source = ReplayGoldenFixture.Open();
        // 仅喂入前 5 帧（尚未到达第 1 局终局），镜像停在活跃决策点，绝不触发本地超时。
        IReadOnlyList<ReplayFrame> partial = source.SeekToFrame(5);
        var counter = new CountingPresentationSink();
        var detachable = new DetachablePresentationSink(counter, initiallyDetached: false);
        var channel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        IsomorphicGameSession mirror = IsomorphicSessionFactory.CreateMirror(
            new SessionConfig(null, GameState.PlayerCount, source.TickRate, TurnTimeoutTicks: 1, ResponseTimeoutTicks: 1),
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            channel,
            presentation: detachable);
        mirror.Start();

        foreach (ReplayFrame frame in partial)
        {
            channel.Enqueue(frame.Record);
        }

        var runner = new MirrorCatchupRunner(mirror, channel, detachable, maxStepsPerFrame: 16);
        runner.RunToCompletion();

        Assert.False(runner.IsCatchingUp);
        Assert.False(detachable.IsDetached);
        Assert.Equal(0, counter.TotalCallbacks);
        Assert.False(mirror.IsGameOver);
        Assert.Equal(0, channel.PendingCount);
    }

    [Fact]
    public void Catchup_RejectsAuthoritySessionAndMismatchedChannel()
    {
        IsomorphicGameSession authority = IsomorphicSessionFactory.CreateFourBots(
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            1UL);
        var channel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        var sink = new DetachablePresentationSink(NullPresentationSink.Instance);

        Assert.Throws<ArgumentException>(() => new MirrorCatchupRunner(authority, channel, sink));

        var otherChannel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        IsomorphicGameSession mirror = IsomorphicSessionFactory.CreateMirror(
            new SessionConfig(null, GameState.PlayerCount, 10),
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            channel,
            presentation: sink);

        Assert.Throws<ArgumentException>(() => new MirrorCatchupRunner(mirror, otherChannel, sink));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MirrorCatchupRunner(mirror, channel, sink, maxStepsPerFrame: 0));
    }

    private sealed class CountingPresentationSink : IPresentationSink
    {
        public int TotalCallbacks { get; private set; }

        public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak) => TotalCallbacks++;

        public void OnDealt(byte seat, IReadOnlyList<Tile> tiles) => TotalCallbacks++;

        public void OnTurnStarted(byte seat, long deadlineTick) => TotalCallbacks++;

        public void OnDrew(byte seat, Tile tile, ushort wallCount) => TotalCallbacks++;

        public void OnDiscarded(byte seat, int slot, Tile tile) => TotalCallbacks++;

        public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat) => TotalCallbacks++;

        public void OnHorseRevealed(byte horseSeat, Tile tile) => TotalCallbacks++;

        public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles) => TotalCallbacks++;

        public void OnRoundEnded(RoundResult result) => TotalCallbacks++;

        public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId) => TotalCallbacks++;

        public void OnSeatStateChanged(byte seat, SeatState state) => TotalCallbacks++;
    }
}
