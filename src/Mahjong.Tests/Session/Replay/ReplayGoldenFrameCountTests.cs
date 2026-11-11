using Mahjong.Session.Replay;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 断言 2：帧数三处一致——<see cref="ReplayReader.FrameCount"/>、Trailer 的 frameCount、
/// <see cref="ReplayReader.ReadAll"/> 按 FrameIndex 去重后的顶层帧数；Batch 子帧展开不增顶层计数。
/// 其中 <see cref="ReplayReader.FrameCount"/> 取自同一 Trailer 字段，与 Trailer 恒等（同源复述）；
/// 独立轴是 Body 实测的顶层帧计数，即 <see cref="ReplayReader.ReadAll"/> 按 FrameIndex 去重后的结果。
/// 另含 T-4 §1 槽位「文件大小 ≤300KB」的夹具大小断言；正文「100–300KB」下界不作断言（CR-M1SPEC-12 已裁定实测 48.5KB）。
/// </summary>
public sealed class ReplayGoldenFrameCountTests
{
    /// <summary>T-4 §1 槽位「文件大小 ≤300KB」的上界，按 300 KiB 计。</summary>
    private const int MaxFixtureBytes = 300 * 1024;

    /// <summary>夹具实测字节数（U-1 实测、Lead 复核）；只作失败消息里的基准，不作下界断言。</summary>
    private const int MeasuredFixtureBytes = 49_688;

    [Fact]
    public void FrameCount_ReaderTrailerAndTopLevelDistinct_AreEqual()
    {
        byte[] file = ReplayGoldenFixture.ReadBytes();
        Assert.True(
            file.Length <= MaxFixtureBytes,
            "夹具实测 " + file.Length + " B（基准 " + MeasuredFixtureBytes + " B），判据 ≤300KB = "
            + MaxFixtureBytes + " B（T-4 §1 槽位「文件大小 ≤300KB」）；超出即不满足该槽位。");

        (long indexOffset, int indexLength, int trailerFrameCount, byte flags) = ReplayTestData.ReadTrailer(file);
        Assert.True(indexOffset > 0);
        Assert.True(indexLength > 0);
        Assert.Equal(1, flags & 0x01);
        Assert.Equal(ReplayGoldenFixture.FrameCount, trailerFrameCount);

        using ReplayReader reader = ReplayReader.Open(ReplayGoldenFixture.FilePath);
        IReadOnlyList<ReplayFrame> frames = reader.ReadAll();

        HashSet<int> topLevel = new();
        foreach (ReplayFrame frame in frames)
        {
            Assert.InRange(frame.FrameIndex, 0, ReplayGoldenFixture.LastFrameIndex);
            topLevel.Add(frame.FrameIndex);
        }

        // reader.FrameCount 与 Trailer frameCount 是同一 4 字节的两次读（ReplayValidation 打开时已强制 Body 帧数 == Trailer），
        // 二者恒等属同源复述；独立轴是下面的 topLevel.Count，即 Body 实测的顶层帧计数。
        Assert.Equal(trailerFrameCount, reader.FrameCount);
        Assert.Equal(reader.FrameCount, topLevel.Count);
        Assert.Equal(ReplayGoldenFixture.FrameCount, reader.FrameCount);
        Assert.Equal(ReplayGoldenFixture.ExpandedFrameCount, frames.Count);
        Assert.True(
            frames.Count > topLevel.Count,
            "子帧展开必须多于顶层帧数，否则去重计数不构成独立证据。");
        Assert.Equal(0, frames[0].FrameIndex);
        Assert.Equal(ReplayGoldenFixture.LastFrameIndex, frames[^1].FrameIndex);
        Assert.Equal(reader.FrameCount - 1, frames[^1].FrameIndex);
    }
}
