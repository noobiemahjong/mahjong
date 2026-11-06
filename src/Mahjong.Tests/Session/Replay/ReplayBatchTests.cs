using System.Buffers.Binary;
using Mahjong.Session.Replay;
using Mahjong.Session.Stream;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// Batch 封包边界：同 tick 合并为单个顶层帧、空 tick 不产帧、Deal(0x03) 只作 Batch 子帧、
/// 顶层 0x03/0x04 拒读、0x04 拒写也拒读。顶层帧只由写侧产 0x01，其余顶层类型用字节构造验证读侧。
/// </summary>
public sealed class ReplayBatchTests
{
    [Fact]
    public void SameTickFrames_AreFusedIntoOneTopLevelBatchFrame()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("same-tick.mjr");

        using (ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header()))
        {
            writer.Append(ReplayTestData.Frame(1, 3, StreamEventKind.Discarded, ReplayTestData.DiscardedPayload(0, 1, 21)));
            writer.Append(ReplayTestData.Frame(2, 3, StreamEventKind.SeatStateChanged, ReplayTestData.SeatStateChangedPayload(1, 2)));
            writer.Append(ReplayTestData.Frame(3, 3, StreamEventKind.HorseRevealed, ReplayTestData.HorseRevealedPayload(2, 33)));
            writer.Close(ReplayTestData.FinalStateHash);
        }

        byte[] file = File.ReadAllBytes(path);
        ReplayHeader.Decode(file, out int headerLength);
        (long indexOffset, _, int frameCount, _) = ReplayTestData.ReadTrailer(file);
        long[] frameOffsets = ReplayTestData.BodyFrameOffsets(file, headerLength, (int)indexOffset);

        Assert.Equal(1, frameCount);
        Assert.Single(frameOffsets);
        Assert.Equal((byte)StreamEventKind.Batch, file[headerLength + 4]);
        Assert.Equal(3, BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(headerLength + 5, 2)));

        using ReplayReader reader = ReplayReader.Open(path);
        Assert.Equal(1, reader.FrameCount);
        IReadOnlyList<ReplayFrame> frames = reader.ReadAll();
        Assert.Equal(3, frames.Count);
        Assert.All(frames, frame => Assert.Equal(0, frame.FrameIndex));
        Assert.Equal(
            new[] { StreamEventKind.Discarded, StreamEventKind.SeatStateChanged, StreamEventKind.HorseRevealed },
            frames.Select(frame => frame.Kind));
    }

    [Fact]
    public void EmptyTicks_ProduceNoFrames()
    {
        using ReplayTempDirectory temp = new();
        string adjacentPath = temp.PathOf("adjacent-ticks.mjr");
        string gapPath = temp.PathOf("empty-ticks.mjr");
        string sameTickPath = temp.PathOf("same-tick-events.mjr");

        // 三种写法的事件数恒为 2：相邻 tick、跨 895 个空 tick、同一 tick。
        // 顶层帧数只随「有事件的 tick 数」变化，不随 tick 跨距增长。
        (int adjacentFrames, int adjacentEvents) = WriteTwoTicks(adjacentPath, 5, 6);
        (int gapFrames, int gapEvents) = WriteTwoTicks(gapPath, 5, 900);
        (int sameTickFrames, int sameTickEvents) = WriteTwoTicks(sameTickPath, 5, 5);

        Assert.Equal(2, adjacentFrames);
        Assert.Equal(2, gapFrames);
        Assert.Equal(adjacentFrames, gapFrames);
        Assert.Equal(2, adjacentEvents);
        Assert.Equal(2, gapEvents);
        Assert.Equal(2, sameTickEvents);

        // 同一 tick 的两条事件合并为一帧：帧数下降而事件数不变，说明空 tick 不产帧、只有 tick 边界才产帧。
        Assert.Equal(1, sameTickFrames);
        Assert.NotEqual(sameTickFrames, gapFrames);

        // 字节面：Body 恰好 2 个顶层帧，空 tick 不插入占位帧。
        byte[] file = File.ReadAllBytes(gapPath);
        ReplayHeader.Decode(file, out int headerLength);
        (long indexOffset, _, int trailerFrames, _) = ReplayTestData.ReadTrailer(file);
        Assert.Equal(2, trailerFrames);
        Assert.Equal(2, ReplayTestData.BodyFrameOffsets(file, headerLength, (int)indexOffset).Length);

        using ReplayReader reader = ReplayReader.Open(gapPath);
        Assert.Equal(new[] { 0, 1 }, reader.ReadAll().Select(frame => frame.FrameIndex));
    }

    /// <summary>在给定两个 tick 各写一条事件，返回（顶层帧数, 展开后事件数）。</summary>
    private static (int TopLevelFrames, int EventCount) WriteTwoTicks(string path, long firstTick, long secondTick)
    {
        using (ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header()))
        {
            writer.Append(ReplayTestData.Frame(1, firstTick, StreamEventKind.SeatStateChanged, ReplayTestData.SeatStateChangedPayload(0, 1)));
            writer.Append(ReplayTestData.Frame(2, secondTick, StreamEventKind.SeatStateChanged, ReplayTestData.SeatStateChangedPayload(3, 2)));
            writer.Close(ReplayTestData.FinalStateHash);
        }

        using ReplayReader reader = ReplayReader.Open(path);
        return (reader.FrameCount, reader.ReadAll().Count);
    }

    [Fact]
    public void Deal_IsOnlyWrittenAsABatchSubFrame()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("deal.mjr");
        byte[] deal = ReplayTestData.DealPayload(1, 5, 6, 7, 8);

        using (ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header()))
        {
            writer.Append(ReplayTestData.Frame(1, 1, StreamEventKind.RoundStarted, ReplayTestData.RoundStartedPayload()));
            writer.Append(ReplayTestData.Frame(2, 1, StreamEventKind.Deal, deal));
            writer.Close(ReplayTestData.FinalStateHash);
        }

        byte[] file = File.ReadAllBytes(path);
        ReplayHeader.Decode(file, out int headerLength);

        Assert.Equal((byte)StreamEventKind.Batch, file[headerLength + 4]);
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(headerLength + 5, 2)));
        Assert.Equal((byte)StreamEventKind.RoundStarted, file[headerLength + 7]);
        Assert.Equal((byte)StreamEventKind.Deal, file[headerLength + 7 + 1 + 5]);

        using ReplayReader reader = ReplayReader.Open(path);
        IReadOnlyList<ReplayFrame> frames = reader.ReadAll();
        Assert.Equal(2, frames.Count);
        Assert.Equal(StreamEventKind.Deal, frames[1].Kind);
        Assert.Equal(deal, frames[1].Payload.ToArray());
    }

    [Fact]
    public void WriterRejectsHandSyncAndBatchFrames()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("rejected-kinds.mjr");

        using ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header());

        Assert.Throws<ArgumentException>(
            () => writer.Append(ReplayTestData.Frame(1, 1, StreamEventKind.HandSync, ReplayTestData.DealPayload(0, 1, 2))));
        Assert.Throws<ArgumentException>(
            () => writer.Append(ReplayTestData.Frame(2, 1, StreamEventKind.Batch, [0x01, 0x00])));
    }

    [Fact]
    public void ReaderRejectsTopLevelDealAndHandSyncFrameTypes()
    {
        using ReplayTempDirectory temp = new();
        ReplayHeader header = ReplayTestData.Header();

        string dealPath = temp.Write(
            "top-level-deal.mjr",
            ReplayTestData.ReplayBytes(header, ReplayTestData.FrameBytes((byte)StreamEventKind.Deal, [0x00, 0x01]), frameCount: 1));
        ReplayFormatException deal = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(dealPath));
        Assert.Equal(ReplayErrorKind.FrameType, deal.Kind);
        Assert.Contains("offset=", deal.Message, StringComparison.Ordinal);

        string handSyncPath = temp.Write(
            "top-level-handsync.mjr",
            ReplayTestData.ReplayBytes(header, ReplayTestData.FrameBytes((byte)StreamEventKind.HandSync, [0x00, 0x01]), frameCount: 1));
        ReplayFormatException handSync = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(handSyncPath));
        Assert.Equal(ReplayErrorKind.FrameType, handSync.Kind);
    }

    [Fact]
    public void ReaderRejectsHandSyncSubFrameInsideBatch()
    {
        using ReplayTempDirectory temp = new();
        ReplayHeader header = ReplayTestData.Header();
        byte[] batch = ReplayTestData.BatchPayload(
            declaredCount: 1,
            ((byte)StreamEventKind.HandSync, new byte[] { 0x02, 0x01, 0x05 }));
        string path = temp.Write("handsyc-sub-frame.mjr", ReplayTestData.ReplayBytes(header, ReplayTestData.FrameBytes((byte)StreamEventKind.Batch, batch), frameCount: 1));

        ReplayFormatException exception = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));

        Assert.Equal(ReplayErrorKind.FrameType, exception.Kind);
        Assert.Contains("0x04", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReaderRejectsBatchWithZeroDeclaredSubFrames()
    {
        using ReplayTempDirectory temp = new();
        ReplayHeader header = ReplayTestData.Header();
        byte[] batch = ReplayTestData.BatchPayload(declaredCount: 0);
        string path = temp.Write("zero-sub-frames.mjr", ReplayTestData.ReplayBytes(header, ReplayTestData.FrameBytes((byte)StreamEventKind.Batch, batch), frameCount: 1));

        ReplayFormatException exception = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));

        Assert.Equal(ReplayErrorKind.BatchMismatch, exception.Kind);
        Assert.Contains("frameCount", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReaderAcceptsTopLevelEventFrameType()
    {
        using ReplayTempDirectory temp = new();
        ReplayHeader header = ReplayTestData.Header();
        byte[] payload = ReplayTestData.RoundStartedPayload(roundNo: 1, bankerSeat: 0, wallCount: 84, dealerStreak: 0);
        string path = temp.Write(
            "top-level-event.mjr",
            ReplayTestData.ReplayBytes(header, ReplayTestData.FrameBytes((byte)StreamEventKind.RoundStarted, payload), frameCount: 1));

        using ReplayReader reader = ReplayReader.Open(path);

        Assert.Equal(1, reader.FrameCount);
        ReplayFrame frame = Assert.Single(reader.ReadAll());
        Assert.Equal(StreamEventKind.RoundStarted, frame.Kind);
        Assert.Equal(0, frame.FrameIndex);
        Assert.Equal(payload, frame.Payload.ToArray());
    }
}
