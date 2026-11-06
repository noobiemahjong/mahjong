using System.Buffers.Binary;
using Mahjong.Core.Protocol;
using Mahjong.Session.Replay;
using Mahjong.Session.Stream;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 单点篡改的分类矩阵：每次只在已写出文件的合法字节上改一处，断言 <see cref="ReplayFormatException.Kind"/>
/// 落在 T-2 §5 校验表的分类上、消息含 offset/expected/actual，且读取不改写文件。
/// 校验顺序为「结构先于摘要」，因此帧长/帧型/批计数这类结构篡改无需重算段摘要。
/// contentHash 不相等单列：Reader 只原样暴露，比对与 <c>ContentMismatch</c> 归 T-3 调用方。
/// </summary>
public sealed class ReplayCorruptionTests
{
    /// <summary>单点篡改的种类；每种对应 U3 注入表的一行。</summary>
    public enum Tamper
    {
        Magic,
        FormatVersion,
        ProtocolVersion,
        RulesVersion,
        BodyHash,
        FrameLength,
        FrameType,
        BatchFrameCount,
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
    [InlineData(Tamper.FormatVersion, ReplayErrorKind.FormatVersion)]
    [InlineData(Tamper.ProtocolVersion, ReplayErrorKind.ProtocolVersion)]
    [InlineData(Tamper.RulesVersion, ReplayErrorKind.RulesVersion)]
    [InlineData(Tamper.BodyHash, ReplayErrorKind.BodyHash)]
    [InlineData(Tamper.FrameLength, ReplayErrorKind.FrameLength)]
    [InlineData(Tamper.FrameType, ReplayErrorKind.FrameType)]
    [InlineData(Tamper.BatchFrameCount, ReplayErrorKind.BatchMismatch)]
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

        // 保持 indexOffset + indexLength == Trailer 起点，只把 indexOffset 挪到 Header 末尾之前。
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

        // 帧长仍在 [2, 65535] 内，但帧尾越过 Index 起点。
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
    public void BatchSubFrameTruncated_IsClassifiedAsBatchMismatch()
    {
        using ReplayTempDirectory temp = new();
        byte[] batch = ReplayTestData.BatchPayload(
            declaredCount: 1,
            ((byte)StreamEventKind.GameEnded, new byte[] { 0x00 }));
        byte[] file = ReplayTestData.ReplayBytes(
            ReplayTestData.Header(),
            ReplayTestData.FrameBytes((byte)StreamEventKind.Batch, batch),
            frameCount: 1);
        ReplayHeader.Decode(file, out int bodyStart);

        // 顶层帧 = 4B 长度 + 1B 类型 + Batch payload（frameCount u16 + 子帧 type + 1B 截断 payload）。
        int subFrameTypeOffset = bodyStart + 4 + 1 + ReplayTestData.BatchHeaderSize;
        int available = batch.Length - ReplayTestData.BatchHeaderSize - 1;

        string path = temp.Write("batch-truncated.mjr", file);
        ReplayFormatException exception = Assert.Throws<ReplayFormatException>(() => ReplayReader.Open(path));

        Assert.Equal(ReplayErrorKind.BatchMismatch, exception.Kind);
        Assert.Equal(
            $"回放格式校验失败（{ReplayErrorKind.BatchMismatch}）：offset={subFrameTypeOffset}，expected=21 字节（GameEnded 头），actual={available} 字节。",
            exception.Message);
    }

    /// <summary>四类单点篡改的完整消息：offset/expected/actual 均取具体数值。</summary>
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
            // Reader 以 Trailer 值为 expected、Body 实测为 actual。
            Tamper.FrameCount =>
                $"回放格式校验失败（{ReplayErrorKind.FrameCount}）：offset={indexOffset}，expected={frameCount + 1} 个顶层帧，actual={frameCount} 个顶层帧；Trailer 记录与 Body 实际不符。",
            Tamper.RoundsCount =>
                $"回放格式校验失败（{ReplayErrorKind.IndexBounds}）：offset={indexOffset}，expected=roundsCount <= 8，actual=9。",
            _ => throw new ArgumentOutOfRangeException(nameof(tamper), tamper, "该篡改种类未固定具体消息。"),
        };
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

    /// <summary>按注入表就地改一处；<see cref="Tamper.Truncated"/> 返回截断后的新数组。</summary>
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

            case Tamper.FormatVersion:
                BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4, 2), 2);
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

            case Tamper.BatchFrameCount:
            {
                ushort declared = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(bodyStart + 5, 2));
                BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(bodyStart + 5, 2), (ushort)(declared + 1));
                break;
            }

            case Tamper.TrailerEquation:
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(trailerOffset + 8, 4), (uint)indexLength + 1);
                break;

            case Tamper.RoundsCount:
                file[(int)indexOffset] = 9;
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
