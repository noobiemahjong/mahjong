using System.Diagnostics;
using System.Globalization;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Support;
using Mahjong.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// C8：新金标 `.mjr` 8 局全量镜像重放与选局拖动（经 <see cref="MirrorCatchupRunner"/>）中位耗时 &lt; 200 ms。
/// </summary>
[Trait("Category", "Benchmark")]
[Collection("replay-benchmark")]
public sealed class ReplaySeekBenchmarkTests
{
    private const int RunCount = 5;
    private const double ThresholdMilliseconds = 200.0;

    private readonly ITestOutputHelper _output;

    public ReplaySeekBenchmarkTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void FullMirrorReplayAndRoundEightSeek_MedianUnderTwoHundredMilliseconds()
    {
        using ReplaySource source = ReplayGoldenFixture.Open();
        int lastFrame = source.LastPlayableFrame;
        int roundEightStart = source.RoundStartFrame(ReplayGoldenFixture.RoundCount - 1);
        Assert.Equal(ReplayGoldenFixture.LastFrameIndex, lastFrame);
        Assert.Equal(ReplayGoldenFixture.StartTicks[^1], roundEightStart);

        // 预热一次 JIT。
        RunMirrorSeek(source, roundEightStart);

        double[] fullReplays = new double[RunCount];
        double[] roundEightSeeks = new double[RunCount];
        for (int run = 0; run < RunCount; run++)
        {
            long fullStartedAt = Stopwatch.GetTimestamp();
            string finalHash = RunMirrorSeek(source, lastFrame);
            fullReplays[run] = Stopwatch.GetElapsedTime(fullStartedAt).TotalMilliseconds;
            Assert.Equal(ReplayGoldenFixture.FinalStateHash, finalHash);

            long dragStartedAt = Stopwatch.GetTimestamp();
            _ = RunMirrorSeek(source, roundEightStart);
            roundEightSeeks[run] = Stopwatch.GetElapsedTime(dragStartedAt).TotalMilliseconds;

            _output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"M2.6-T4 mirror replay run {run + 1}/{RunCount}: full8Rounds={fullReplays[run]:F3} ms, seekRound8={roundEightSeeks[run]:F3} ms"));
        }

        double fullMedian = Median(fullReplays);
        double roundEightMedian = Median(roundEightSeeks);
        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"M2.6-T4 mirror replay median (threshold {ThresholdMilliseconds:F0} ms): full8Rounds={fullMedian:F3} ms, seekRound8={roundEightMedian:F3} ms"));

        Assert.True(
            fullMedian < ThresholdMilliseconds,
            $"8 局全量镜像重放中位 {fullMedian:F3} ms 必须小于 {ThresholdMilliseconds:F0} ms。");
        Assert.True(
            roundEightMedian < ThresholdMilliseconds,
            $"拖动到第 8 局中位 {roundEightMedian:F3} ms 必须小于 {ThresholdMilliseconds:F0} ms。");
    }

    private static string RunMirrorSeek(ReplaySource source, int targetFrame)
    {
        IReadOnlyList<ReplayFrame> prefix = source.SeekToFrame(targetFrame);
        var channel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        var sink = new DetachablePresentationSink(NullPresentationSink.Instance);
        IsomorphicGameSession mirror = IsomorphicSessionFactory.CreateMirror(
            new SessionConfig(null, GameState.PlayerCount, source.TickRate),
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            channel,
            presentation: sink);
        mirror.Start();

        for (int index = 0; index < prefix.Count; index++)
        {
            channel.Enqueue(prefix[index].Record);
        }

        new MirrorCatchupRunner(mirror, channel, sink).RunToCompletion();
        return StateHash.ComputePublicView(mirror.State, SyncStreamViewer.PanoramaSeat);
    }

    private static double Median(double[] samples)
    {
        double[] sorted = (double[])samples.Clone();
        Array.Sort(sorted);
        return BenchmarkStatistics.Median(sorted);
    }
}
