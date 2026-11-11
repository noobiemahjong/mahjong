using Xunit;

namespace Mahjong.Tests.Session.Support;

/// <summary>
/// 回放基准的禁并行集合：<see cref="GC.GetTotalMemory(bool)"/> 是进程级指标，
/// 与其他测试类并行时会被它们的分配污染，回放结构内存与 seek 取数必须独占进程。
/// </summary>
[CollectionDefinition("replay-benchmark", DisableParallelization = true)]
public sealed class ReplayBenchmarkCollection
{
}
