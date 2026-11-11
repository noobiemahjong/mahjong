using System.Diagnostics;
using System.Globalization;
using Mahjong.Session.Replay;
using Mahjong.Tests.Session.Support;
using Mahjong.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 性能 §3 行 1/行 2：8 局全量静默重放与拖动到第 8 局，各 5 次取中位，门槛 200 ms。
/// 用 <see cref="Stopwatch"/> 包一次 <see cref="ReplaySource.SeekToFrame"/>；打开与内容校验在计时之外。
/// 第一项 <c>SeekToFrame(LastPlayableFrame)</c> 命中「返回已展开列表」快速路径（零复制零解码），
/// 该值是此 API 的下界，真实解码成本在 <see cref="ReplaySource.Open"/>；真实拖动成本由本用例第二项与
/// AOT 冒烟的 REPLAY SEEK MS 覆盖，不要把第一项读成 8 局重放成本。
/// 数值来自 JIT 进程（CR-M1SPEC-10）；AOT 侧佐证由 AOT 冒烟的 REPLAY SEEK MS 单行提供。
/// 集合 "replay-benchmark" 禁并行：计时不得与其它测试类的分配交错。
/// </summary>
[Trait("Category", "Benchmark")]
[Collection("replay-benchmark")]
public sealed class ReplaySeekBenchmarkTests
{
    /// <summary>每项的采样次数。</summary>
    private const int RunCount = 5;

    /// <summary>门槛：中位必须小于 200 ms。</summary>
    private const double ThresholdMilliseconds = 200.0;

    private readonly ITestOutputHelper _output;

    public ReplaySeekBenchmarkTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void FullReplayAndRoundEightSeek_MedianUnderTwoHundredMilliseconds()
    {
        using ReplaySource source = ReplayGoldenFixture.Open();
        int lastFrame = source.LastPlayableFrame;
        int roundEightStart = source.RoundStartFrame(ReplayGoldenFixture.RoundCount - 1);
        Assert.Equal(ReplayGoldenFixture.LastFrameIndex, lastFrame);
        Assert.Equal(ReplayGoldenFixture.StartTicks[^1], roundEightStart);

        double[] fullPulls = new double[RunCount];
        double[] roundEightPulls = new double[RunCount];
        for (int run = 0; run < RunCount; run++)
        {
            long fullStartedAt = Stopwatch.GetTimestamp();
            IReadOnlyList<ReplayFrame> full = source.SeekToFrame(lastFrame);
            fullPulls[run] = Stopwatch.GetElapsedTime(fullStartedAt).TotalMilliseconds;
            Assert.Equal(ReplayGoldenFixture.ExpandedFrameCount, full.Count);
            Assert.Equal(lastFrame, full[^1].FrameIndex);

            long dragStartedAt = Stopwatch.GetTimestamp();
            IReadOnlyList<ReplayFrame> drag = source.SeekToFrame(roundEightStart);
            roundEightPulls[run] = Stopwatch.GetElapsedTime(dragStartedAt).TotalMilliseconds;
            Assert.NotEmpty(drag);
            Assert.Equal(roundEightStart, drag[^1].FrameIndex);

            _output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"M1-T4 replay seek round {run + 1}/{RunCount} (JIT): full={fullPulls[run]:F6} ms (API 下界，非 8 局重放成本) dragRound8={roundEightPulls[run]:F6} ms"));
        }

        double fullMedian = Median(fullPulls);
        double roundEightMedian = Median(roundEightPulls);
        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"M1-T4 replay seek median (JIT, threshold {ThresholdMilliseconds:F0} ms): full={fullMedian:F6} ms (API 下界) dragRound8={roundEightMedian:F6} ms"));
        _output.WriteLine(
            "M1-T4 replay seek note (JIT): full 取自 SeekToFrame(LastPlayableFrame) 的「返回已展开列表」快速路径（零复制零解码），"
            + "是该 API 的下界，真实解码成本在 ReplaySource.Open；真实拖动成本由本用例第二项与 AOT 冒烟的 REPLAY SEEK MS 覆盖。");

        Assert.True(
            fullMedian < ThresholdMilliseconds,
            "8 局全量重放中位 " + fullMedian.ToString("F3", CultureInfo.InvariantCulture)
            + " ms 必须小于 200 ms。该值取自 SeekToFrame(LastPlayableFrame) 命中「返回已展开列表」快速路径（零复制零解码），"
            + "是此 API 的下界，真实解码成本在 ReplaySource.Open；真实拖动成本由本用例第二项与 AOT 冒烟的 REPLAY SEEK MS 覆盖。");
        Assert.True(
            roundEightMedian < ThresholdMilliseconds,
            "拖动到第 8 局中位 " + roundEightMedian.ToString("F3", CultureInfo.InvariantCulture)
            + " ms 必须小于 200 ms。该项走切片复制，是拖动成本的 JIT 取数；真实播放解码成本在 ReplaySource.Open，"
            + "AOT 侧由 REPLAY SEEK MS 覆盖。");
    }

    /// <summary>中位数：复制后升序排列，按 nearest-rank p50 取值。</summary>
    /// <param name="samples">每轮一个样本。</param>
    /// <returns>中位值。</returns>
    private static double Median(double[] samples)
    {
        double[] sorted = (double[])samples.Clone();
        Array.Sort(sorted);
        return BenchmarkStatistics.Median(sorted);
    }
}
