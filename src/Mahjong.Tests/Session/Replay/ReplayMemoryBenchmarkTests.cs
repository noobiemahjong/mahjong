using System.Globalization;
using Mahjong.Session.Replay;
using Mahjong.Tests.Session.Support;
using Mahjong.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 性能 §3 行 6：回放结构内存——<see cref="GC.GetTotalMemory(bool)"/> 在 <see cref="ReplaySource.Open"/> 前后差，
/// 3 次取中位，门槛 1 MB；每次采样前强制回收，内容目录预热在计时之外。
/// 前后差含 Open 内未回收的临时分配（Body 解析的 List 与 ToArray、payload 切片引用的 48KB 文件字节），
/// 是结构内存的上界而非净结构量。
/// 数值来自 JIT 进程（CR-M1SPEC-10）；口径只含托管堆，不含文件缓存与进程私有内存。
/// 集合 "replay-benchmark" 禁并行：GetTotalMemory 是进程级指标，并行测试的分配会污染前后差。
/// </summary>
[Trait("Category", "Benchmark")]
[Collection("replay-benchmark")]
public sealed class ReplayMemoryBenchmarkTests
{
    /// <summary>采样次数。</summary>
    private const int RunCount = 3;

    /// <summary>门槛：中位必须小于 1 MB。</summary>
    private const double ThresholdMegabytes = 1.0;

    private readonly ITestOutputHelper _output;

    public ReplayMemoryBenchmarkTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void ReplaySourceStructureMemory_MedianUnderOneMegabyte()
    {
        double[] megabytes = new double[RunCount];
        long[] bytes = new long[RunCount];

        // 预热内容目录：首次 Load 的分配不计入结构内存。
        _ = ReplayGoldenFixture.Content.ContentHash.Length;

        for (int run = 0; run < RunCount; run++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            long before = GC.GetTotalMemory(forceFullCollection: false);
            using (ReplaySource source = ReplayGoldenFixture.Open())
            {
                Assert.Equal(ReplayGoldenFixture.ExpandedFrameCount, source.Frames.Count);
                Assert.Equal(ReplayGoldenFixture.FrameCount, source.FrameCount);
                // 上界而非净结构量：Open 内部 ParseBody 先建 List 再 ToArray，payload 切片又引用整份文件字节；
                // 这些临时分配尚未回收，一并计入 after - before。
                long after = GC.GetTotalMemory(forceFullCollection: false);
                GC.KeepAlive(source);
                bytes[run] = after - before;
            }

            megabytes[run] = bytes[run] / (1024.0 * 1024.0);
            _output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"M1-T4 replay memory round {run + 1}/{RunCount} (JIT): delta={bytes[run]} B ({megabytes[run]:F3} MB, 含 Open 内未回收临时分配，为上界)"));
        }

        double median = Median(megabytes);
        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"M1-T4 replay memory median (JIT, threshold {ThresholdMegabytes:F1} MB): {median:F3} MB"));
        _output.WriteLine(
            "M1-T4 replay memory note (JIT): 前后差含 Open 内未回收的临时分配（Body 解析 List/ToArray、48KB 文件字节），"
            + "是结构内存上界，不是净结构量。");

        Assert.True(
            median < ThresholdMegabytes,
            "回放结构内存中位 " + median.ToString("F3", CultureInfo.InvariantCulture) + " MB 必须小于 1 MB。");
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
