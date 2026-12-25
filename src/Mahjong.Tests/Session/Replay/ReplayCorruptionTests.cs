using System.Buffers.Binary;
using Mahjong.Core.Protocol;
using Mahjong.Session.Replay;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 单点篡改的分类矩阵：每次只在已写出 v2 文件的合法字节上改一处，断言 <see cref="ReplayFormatException.Kind"/>
/// 落在准确分类上（旧版 v1 明确报 <see cref="ReplayErrorKind.UnsupportedVersion"/>）、消息含 offset/expected/actual，
/// 且读取不改写文件。
/// </summary>
public sealed class ReplayCorruptionTests
{
    public enum Tamper
    {
        Magic,
        UnsupportedVersion,
        ProtocolVersion,
        RulesVersion,
        BodyHash,
        FrameLength,
        FrameType,
        BatchRecordCount,
        TrailerEquation,
        RoundsCount,
        CheckpointsCount,
        FirstFrameOffset,
        FrameCount,
        Truncated,
    }

    [Fact]
    public void UntamperedReplay_OpensAndKeepsItsBytes()
    {
        using ReplayTempDirectory temp = new();
        byte[] file = ReplayTestData.ValidReplayBytes();
        string path = temp.Write("valid.mjr", file);

        using ReplayReader reader = ReplayReader.Open(path);

        Assert.Equal(4, reader.FrameCount);
        Assert.Equal(7, reader.ReadAll().Count);
        Assert.True(reader.IsCompleted);
        Assert.Equal(file, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(Tamper.Magic, ReplayErrorKind.Magic)]
    [InlineData(Tamper.UnsupportedVersion, ReplayErrorKind.UnsupportedVersion)]
    [InlineData(Tamper.ProtocolVersion, ReplayErrorKind.ProtocolVersion)]
    [InlineData(Tamper.RulesVersion, ReplayErrorKind.RulesVersion)]
    [InlineData(Tamper.BodyHash, ReplayErrorKind.BodyHash)]
    [InlineData(Tamper.FrameLength, ReplayErrorKind.FrameLength)]
    [InlineData(Tamper.FrameType, ReplayErrorKind.FrameType)]
    [InlineData(Tamper.BatchRecordCount, ReplayErrorKind.BatchMismatch)]
    [InlineData(Tamper.TrailerEquation, ReplayErrorKind.TrailerBounds)]
    [InlineData(Tamper.RoundsCount, ReplayErrorKind.IndexBounds)]
    [InlineData(Tamper.CheckpointsCount, ReplayErrorKind.IndexBounds)]
    [InlineData(Tamper.FirstFrameOffset, ReplayErrorKind.IndexBounds)]
    [InlineData(Tamper.FrameCount, ReplayErrorKind.FrameCount)]
    [InlineData(Tamper.Truncated, ReplayErrorKind.Truncated)]
    public void SinglePointTamper_IsClassifiedWithOffsetAndLeavesFileUnchanged(Tamper tamper, ReplayErrorKind expected)
    {
        using ReplayTempDirectory temp = new();
        byte[] original = ReplayTestData.ValidReplayBytes();
        byte[] tampered = Apply((byte[])original.Clone(), tamper);
        string path = temp.Write("tampered-" + tamper + ".mjr", tampered);

        ReplayFormatException exception = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));

        Assert.Equal(expected, exception.Kind);
        Assert.Matches(@"offset=\d+", exception.Message);
        Assert.Contains("expected=", exception.Message, StringComparison.Ordinal);
        Assert.Contains("actual=", exception.Message, StringComparison.Ordinal);
        Assert.NotEqual(original, tampered);
        Assert.Equal(tampered, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(Tamper.ProtocolVersion)]
    [InlineData(Tamper.FrameLength)]
    [InlineData(Tamper.FrameCount)]
    [InlineData(Tamper.RoundsCount)]
    public void SinglePointTamper_PinsConcreteOffsetExpectedAndActual(Tamper tamper)
    {
        using ReplayTempDirectory temp = new();
        byte[] original = ReplayTestData.ValidReplayBytes();
        string path = temp.Write("pinned-" + tamper + ".mjr", Apply((byte[])original.Clone(), tamper));

        ReplayFormatException exception = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));

        Assert.Equal(ExpectedTamperMessage(tamper, original), exception.Message);
    }

    [Fact]
    public void IndexOffsetBeforeHeader_IsClassifiedAsTrailerBounds()
    {
        using ReplayTempDirectory temp = new();
        byte[] file = ReplayTestData.ReplayBytes(ReplayTestData.Header(), [], frameCount: 0);
        ReplayHeader.Decode(file, out int headerLength);
        int trailerOffset = file.Length - ReplayFormat.TrailerSize;

        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(trailerOffset, 8), (ulong)(headerLength - 1));
        BinaryPrimitives.WriteUInt32LittleEndian(
            file.AsSpan(trailerOffset + 8, 4),
            (uint)(trailerOffset - (headerLength - 1)));

        string path = temp.Write("index-before-header.mjr", file);
        ReplayFormatException exception = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));

        Assert.Equal(ReplayErrorKind.TrailerBounds, exception.Kind);
        Assert.Equal(
            $"回放格式校验失败（{ReplayErrorKind.TrailerBounds}）：offset={trailerOffset}，expected=indexOffset >= {headerLength}（Header 末尾），actual={headerLength - 1}。",
            exception.Message);
    }

    [Fact]
    public void FrameEndPastIndexStart_IsClassifiedAsFrameLength()
    {
        using ReplayTempDirectory temp = new();
        byte[] file = ReplayTestData.ValidReplayBytes();
        ReplayHeader.Decode(file, out int bodyStart);
        (long indexOffset, _, _, _) = ReplayTestData.ReadTrailer(file);

        const uint oversizedFrameLength = 60_000;
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(bodyStart, 4), oversizedFrameLength);

        string path = temp.Write("frame-past-index.mjr", file);
        ReplayFormatException exception = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));

        Assert.Equal(ReplayErrorKind.FrameLength, exception.Kind);
        Assert.Equal(
            $"回放格式校验失败（{ReplayErrorKind.FrameLength}）：offset={bodyStart}，expected=帧尾 <= {indexOffset}（Index 起点），actual={bodyStart + 4 + oversizedFrameLength}。",
            exception.Message);
    }

    [Fact]
    public void SyncBatchTruncatedRecord_IsClassifiedAsBatchMismatch()
    {
        using ReplayTempDirectory temp = new();
        // authorityTick(8B) + recordCount(1) + SyncKind.ActionAnswer(1B) + Seq=1(8B) + 仅 1 字节截断载荷。
        byte[] payload = new byte[8 + 2 + 1 + 8 + 1];
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(8, 2), 1);
        payload[10] = 3; // ActionAnswer
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(11, 8), 1);

        byte[] file = ReplayTestData.ReplayBytes(
            ReplayTestData.Header(),
            ReplayTestData.FrameBytes(ReplayFormat.SyncBatchFrameType, payload),
            frameCount: 1);

        string path = temp.Write("batch-truncated.mjr", file);
        ReplayFormatException exception = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));

        Assert.Equal(ReplayErrorKind.BatchMismatch, exception.Kind);
    }

    [Fact]
    public void ContentHashMismatch_IsNotAReaderClassification()
    {
        using ReplayTempDirectory temp = new();
        byte[] file = ReplayTestData.ValidReplayBytes();
        for (int index = 0; index < ReplayFormat.ContentHashSize; index++)
        {
            file[10 + index] = (byte)(0xA0 + index);
        }

        string path = temp.Write("content-hash.mjr", file);

        using ReplayReader reader = ReplayReader.Open(path);

        Assert.Equal(file[10..(10 + ReplayFormat.ContentHashSize)], reader.Header.ContentHash.ToArray());
        Assert.Equal(12, Enum.GetValues<ReplayErrorKind>().Length);
        Assert.DoesNotContain(Enum.GetNames<ReplayErrorKind>(), name => name == "ContentMismatch");
    }

    private static string ExpectedTamperMessage(Tamper tamper, byte[] original)
    {
        ReplayHeader.Decode(original, out int bodyStart);
        (long indexOffset, _, int frameCount, _) = ReplayTestData.ReadTrailer(original);

        return tamper switch
        {
            Tamper.ProtocolVersion =>
                $"回放格式校验失败（{ReplayErrorKind.ProtocolVersion}）：offset={ReplayFormat.MagicSize + 2}，expected={ProtocolVersion.Value}，actual=9。",
            Tamper.FrameLength =>
                $"回放格式校验失败（{ReplayErrorKind.FrameLength}）：offset={bodyStart}，expected=[{ReplayFormat.MinFrameLength}, {ReplayFormat.MaxFrameLength}]，actual=1。",
            Tamper.FrameCount =>
                $"回放格式校验失败（{ReplayErrorKind.FrameCount}）：offset={indexOffset}，expected={frameCount + 1} 个顶层帧，actual={frameCount} 个顶层帧；Trailer 记录与 Body 实际不符。",
            Tamper.RoundsCount =>
                $"回放格式校验失败（{ReplayErrorKind.IndexBounds}）：offset={indexOffset}，expected=roundsCount <= {ReplayFormat.MaxRounds}，actual={ReplayFormat.MaxRounds + 1}。",
            _ => throw new ArgumentOutOfRangeException(nameof(tamper), tamper, "该篡改种类未固定具体消息。"),
        };
    }

    private static byte[] Apply(byte[] file, Tamper tamper)
    {
        ReplayHeader.Decode(file, out int bodyStart);
        (long indexOffset, int indexLength, _, _) = ReplayTestData.ReadTrailer(file);
        int trailerOffset = file.Length - ReplayFormat.TrailerSize;

        switch (tamper)
        {
            case Tamper.Magic:
                file[0] = (byte)'X';
                break;

            case Tamper.UnsupportedVersion:
                // 模拟旧事件流 v1 文件：formatVersion 置为 1，必须明确报 UnsupportedVersion。
                BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4, 2), 1);
                break;

            case Tamper.ProtocolVersion:
                BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(6, 2), 9);
                break;

            case Tamper.RulesVersion:
                BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(8, 2), 9);
                break;

            case Tamper.BodyHash:
                file[^1] ^= 0xFF;
                break;

            case Tamper.FrameLength:
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(bodyStart, 4), 1);
                break;

            case Tamper.FrameType:
                file[bodyStart + 4] = 0x02;
                break;

            case Tamper.BatchRecordCount:
            {
                // 顶层同步批布局：length(4) + type(1) + authorityTick(8) + recordCount(2)。
                int countOffset = bodyStart + 4 + 1 + 8;
                ushort declared = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(countOffset, 2));
                BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(countOffset, 2), (ushort)(declared + 1));
                break;
            }

            case Tamper.TrailerEquation:
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(trailerOffset + 8, 4), (uint)indexLength + 1);
                break;

            case Tamper.RoundsCount:
                file[(int)indexOffset] = (byte)(ReplayFormat.MaxRounds + 1);
                break;

            case Tamper.CheckpointsCount:
            {
                byte roundsCount = file[(int)indexOffset];
                int cursor = (int)indexOffset + 1 + (roundsCount * ReplayFormat.IndexEntrySize);
                BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(cursor, 2), 1);
                break;
            }

            case Tamper.FirstFrameOffset:
                BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan((int)indexOffset + 10, 8), 1);
                break;

            case Tamper.FrameCount:
            {
                uint declared = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(trailerOffset + 12, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(trailerOffset + 12, 4), declared + 1);
                break;
            }

            case Tamper.Truncated:
                return file[..100];

            default:
                throw new ArgumentOutOfRangeException(nameof(tamper), tamper, "未定义的篡改种类。");
        }

        return file;
    }
}
