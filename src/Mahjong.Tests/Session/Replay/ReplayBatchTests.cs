using System.Buffers.Binary;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// v2 同步批封包边界：同 tick 合并为单个顶层批帧、空 tick 不产帧、
/// 禁止 <see cref="ZoneKind.Wall"/> 未摸牌墙揭示、禁止 <see cref="SeatControlKind.UiAttachMode"/> 入盘、
/// 连续 Seq 校验与非批顶层帧拒读。
/// </summary>
public sealed class ReplayBatchTests
{
    [Fact]
    public void SameTickRecords_AreFusedIntoOneTopLevelSyncBatchFrame()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("same-tick.mjr");

        using (ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header()))
        {
            writer.Append(3, ReplayTestData.SyncBanker(1, 0, 3));
            writer.Append(3, ReplayTestData.SyncSeatState(2, 1, SeatState.Bot));
            writer.Append(3, ReplayTestData.SyncReveal(3, ZoneKind.Revealed, ZoneId.PublicSeat, 0, 33, RevealReason.Horse));
            writer.Close(ReplayTestData.FinalStateHash);
        }

        byte[] file = File.ReadAllBytes(path);
        ReplayHeader.Decode(file, out int headerLength);
        (long indexOffset, _, int frameCount, _) = ReplayTestData.ReadTrailer(file);
        long[] frameOffsets = ReplayTestData.BodyFrameOffsets(file, headerLength, (int)indexOffset);

        Assert.Equal(1, frameCount);
        Assert.Single(frameOffsets);
        Assert.Equal(ReplayFormat.SyncBatchFrameType, file[headerLength + 4]);
        Assert.Equal(3L, BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(headerLength + 5, 8)));
        Assert.Equal(3, BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(headerLength + 13, 2)));

        using ReplayReader reader = ReplayReader.Open(path);
        Assert.Equal(1, reader.FrameCount);
        IReadOnlyList<ReplayFrame> frames = reader.ReadAll();
        Assert.Equal(3, frames.Count);
        Assert.All(frames, frame => Assert.Equal(0, frame.FrameIndex));
        Assert.All(frames, frame => Assert.Equal(3L, frame.AuthorityTick));
        Assert.Equal(
            new[] { SyncKind.SyncValue, SyncKind.SeatControl, SyncKind.CardReveal },
            frames.Select(frame => frame.Record.Kind));
    }

    [Fact]
    public void EmptyTicks_ProduceNoFrames()
    {
        using ReplayTempDirectory temp = new();
        string adjacentPath = temp.PathOf("adjacent-ticks.mjr");
        string gapPath = temp.PathOf("empty-ticks.mjr");
        string sameTickPath = temp.PathOf("same-tick-events.mjr");

        (int adjacentFrames, int adjacentRecords) = WriteTwoTicks(adjacentPath, 5, 6);
        (int gapFrames, int gapRecords) = WriteTwoTicks(gapPath, 5, 900);
        (int sameTickFrames, int sameTickRecords) = WriteTwoTicks(sameTickPath, 5, 5);

        Assert.Equal(2, adjacentFrames);
        Assert.Equal(2, gapFrames);
        Assert.Equal(2, adjacentRecords);
        Assert.Equal(2, gapRecords);
        Assert.Equal(2, sameTickRecords);
        Assert.Equal(1, sameTickFrames);

        using ReplayReader reader = ReplayReader.Open(gapPath);
        Assert.Equal(new[] { 0, 1 }, reader.ReadAll().Select(frame => frame.FrameIndex));
    }

    [Fact]
    public void WriterRejectsWallRevealAndUiAttachModeAndSeqGap()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("rejected-records.mjr");

        using ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header());

        Assert.Throws<ArgumentException>(() => writer.Append(
            1,
            ReplayTestData.SyncReveal(1, ZoneKind.Wall, ZoneId.PublicSeat, 0, 1, RevealReason.Draw)));
        Assert.Throws<ArgumentException>(() => writer.Append(
            1,
            SyncRecord.FromSeatControl(SeatControlPayload.ForUiAttachMode(0, UiAttachMode.Detached), 1)));
        Assert.Throws<ArgumentException>(() => writer.Append(
            1,
            ReplayTestData.SyncBanker(2, 0, 1)));
    }

    [Fact]
    public void ReaderRejectsNonBatchTopLevelTypeAndZeroRecordCountAndWallReveal()
    {
        using ReplayTempDirectory temp = new();
        ReplayHeader header = ReplayTestData.Header();

        string badTypePath = temp.Write(
            "bad-top-level.mjr",
            ReplayTestData.ReplayBytes(header, ReplayTestData.FrameBytes(0x10, [0x00, 0x01]), frameCount: 1));
        ReplayFormatException badType = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(badTypePath));
        Assert.Equal(ReplayErrorKind.FrameType, badType.Kind);

        byte[] zeroRecords = new byte[10];
        string zeroPath = temp.Write(
            "zero-records.mjr",
            ReplayTestData.ReplayBytes(header, ReplayTestData.FrameBytes(ReplayFormat.SyncBatchFrameType, zeroRecords), frameCount: 1));
        ReplayFormatException zero = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(zeroPath));
        Assert.Equal(ReplayErrorKind.BatchMismatch, zero.Kind);

        // 构造含 ZoneKind.Wall 的批帧：读侧必须拒读。
        byte[] wallBatch = new byte[10 + 9 + 7];
        BinaryPrimitives.WriteUInt16LittleEndian(wallBatch.AsSpan(8, 2), 1);
        wallBatch[10] = (byte)SyncKind.CardReveal;
        BinaryPrimitives.WriteInt64LittleEndian(wallBatch.AsSpan(11, 8), 1);
        wallBatch[19] = (byte)ZoneKind.Wall;
        wallBatch[20] = ZoneId.PublicSeat;
        BinaryPrimitives.WriteUInt16LittleEndian(wallBatch.AsSpan(21, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(wallBatch.AsSpan(23, 2), 1);
        wallBatch[25] = (byte)RevealReason.Draw;
        string wallPath = temp.Write(
            "wall-reveal.mjr",
            ReplayTestData.ReplayBytes(header, ReplayTestData.FrameBytes(ReplayFormat.SyncBatchFrameType, wallBatch), frameCount: 1));
        ReplayFormatException wall = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(wallPath));
        Assert.Equal(ReplayErrorKind.FrameType, wall.Kind);
    }

    private static (int TopLevelFrames, int RecordCount) WriteTwoTicks(string path, long firstTick, long secondTick)
    {
        using (ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header()))
        {
            writer.Append(firstTick, ReplayTestData.SyncSeatState(1, 0, SeatState.Online));
            writer.Append(secondTick, ReplayTestData.SyncSeatState(2, 3, SeatState.Bot));
            writer.Close(ReplayTestData.FinalStateHash);
        }

        using ReplayReader reader = ReplayReader.Open(path);
        return (reader.FrameCount, reader.ReadAll().Count);
    }
}
