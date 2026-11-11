using Mahjong.Session.Replay;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 断言 3：两次播放逐帧三元组全等——两个独立 <see cref="ReplaySource"/> 各打开并解码同一文件一次，
/// 都按 (FrameIndex, Kind, Payload) 逐项比较；空序列与去重后的短序列都不算通过。
/// 同一 source 第二次 seek 在目标为 <see cref="ReplaySource.LastPlayableFrame"/> 时返回内部已展开列表本身
/// （<see cref="ReplaySource.SeekToFrame"/> 的快速路径），与自身比较恒真、不构成独立证据，故不作该断言。
/// 只比较解码后帧与 payload 字节，不比较整文件字节（重录的 Header 时刻、replayId 与 Body 摘要每次不同）。
/// </summary>
public sealed class ReplayGoldenTwoPlaysTests
{
    [Fact]
    public void TwoPlays_ProduceIdenticalFrameTriples()
    {
        using ReplaySource first = ReplayGoldenFixture.Open();
        IReadOnlyList<ReplayFrame> playOne = first.SeekToFrame(first.LastPlayableFrame);
        using ReplaySource second = ReplayGoldenFixture.Open();
        IReadOnlyList<ReplayFrame> playTwo = second.SeekToFrame(second.LastPlayableFrame);

        // 两次播放的证据只由两个独立 source 承担：各自打开并解码同一文件，逐帧一致的比较才有意义。
        // 同一 source 复取在目标为 LastPlayableFrame 时返回同一已展开列表实例，与自身比较恒真，因此不作独立证据。
        Assert.NotSame(first, second);
        Assert.False(
            ReferenceEquals(playOne, playTwo),
            "两次播放的帧列表不得是同一实例，否则逐帧一致退化为同一对象对自身比较，不构成证据。");
        Assert.NotEmpty(playOne);
        Assert.NotEmpty(playTwo);
        Assert.True(
            playOne.Count >= first.FrameCount,
            "展开序列不得短于 FrameCount，否则「两次都短」会假相等。");
        Assert.Equal(ReplayGoldenFixture.ExpandedFrameCount, playOne.Count);
        Assert.Equal(ReplayGoldenFixture.LastFrameIndex, first.LastPlayableFrame);
        Assert.Equal(ReplayGoldenFixture.LastFrameIndex, playOne[^1].FrameIndex);
        Assert.Contains(playOne, frame => frame.Payload.Length > 0);

        AssertSameSequence(playOne, playTwo);

        // 同一顶层帧号出现多帧：证明比较覆盖 Batch 子帧，按帧号去重的实现不能通过。
        Assert.Contains(playOne.GroupBy(frame => frame.FrameIndex), group => group.Count() > 1);
    }

    /// <summary>逐项比较两次独立播放的帧号、种类与 payload 字节，并要求末帧号相等。</summary>
    /// <param name="expected">基准播放序列。</param>
    /// <param name="actual">待比较的播放序列。</param>
    private static void AssertSameSequence(IReadOnlyList<ReplayFrame> expected, IReadOnlyList<ReplayFrame> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int index = 0; index < expected.Count; index++)
        {
            Assert.Equal(expected[index].FrameIndex, actual[index].FrameIndex);
            Assert.Equal(expected[index].Kind, actual[index].Kind);
            Assert.True(
                expected[index].Payload.Span.SequenceEqual(actual[index].Payload.Span),
                "第 " + index + " 帧（顶层帧号 " + expected[index].FrameIndex + "，" + expected[index].Kind
                + "）payload 不一致：两次播放取自两个独立 ReplaySource 的独立解码结果。");
        }

        Assert.Equal(expected[^1].FrameIndex, actual[^1].FrameIndex);
    }
}
