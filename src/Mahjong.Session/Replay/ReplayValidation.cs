using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Replay;

/// <summary>Trailer 81 字节的反读结果：Index 定位、顶层帧数、全景终态哈希、完成标志与 Body 摘要。</summary>
internal readonly record struct ReplayTrailer(
    long IndexOffset,
    int IndexLength,
    long FrameCount,
    ReadOnlyMemory<byte> FinalStateHash,
    byte Flags,
    ReadOnlyMemory<byte> BodyHash)
{
    internal bool IsCompleted => (Flags & 1) != 0;
}

/// <summary>Body 的解析结果：展开后的同步记录帧、顶层批帧偏移与顶层批帧数。</summary>
internal sealed class ReplayBody
{
    internal ReplayBody(ReplayFrame[] frames, long[] frameOffsets, int frameCount)
    {
        Frames = frames;
        FrameOffsets = frameOffsets;
        FrameCount = frameCount;
    }

    internal ReplayFrame[] Frames { get; }

    internal long[] FrameOffsets { get; }

    internal int FrameCount { get; }
}

/// <summary>一次完整结构校验的产物：Header、展开帧、局元数据与 Trailer。</summary>
internal sealed class ReplayContents
{
    internal ReplayContents(ReplayHeader header, ReplayFrame[] frames, ReplayRound[] rounds, ReplayTrailer trailer)
    {
        Header = header;
        Frames = frames;
        Rounds = rounds;
        Trailer = trailer;
    }

    internal ReplayHeader Header { get; }

    internal ReplayFrame[] Frames { get; }

    internal ReplayRound[] Rounds { get; }

    internal ReplayTrailer Trailer { get; }
}

/// <summary>
/// 回放 v2 文件结构校验：长度与 Header、版本门控（旧版明确报 <see cref="ReplayErrorKind.UnsupportedVersion"/>）、
/// Trailer 反读、Body 同步批与连续序号校验、Body SHA-256 摘要与 Index 校验。
/// </summary>
internal static class ReplayValidation
{
    /// <summary>检查一整个回放文件的字节段。</summary>
    internal static ReplayContents Validate(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);

        int minimumLength = ReplayFormat.TrailerSize + ReplayFormat.HeaderFixedSize + ReplayFormat.SettingsCountSize;
        if (data.Length < minimumLength)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.Truncated,
                data.Length,
                expected: ">= " + minimumLength + " 字节（最短 Header 与 Trailer）",
                actual: data.Length + " 字节");
        }

        ReplayHeader header = ReplayHeader.Decode(data, out int headerLength);
        int minimumWithHeader = ReplayFormat.TrailerSize + headerLength;
        if (data.Length < minimumWithHeader)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.Truncated,
                headerLength,
                expected: ">= " + minimumWithHeader + " 字节（Header " + headerLength + " 字节 + Trailer）",
                actual: data.Length + " 字节");
        }

        ValidateVersions(header);
        ReplayTrailer trailer = ReadTrailer(data, headerLength);
        ReplayBody body = ParseBody(data, headerLength, trailer.IndexOffset);
        if (body.FrameCount != trailer.FrameCount)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.FrameCount,
                trailer.IndexOffset,
                expected: trailer.FrameCount.ToString(CultureInfo.InvariantCulture) + " 个顶层帧",
                actual: body.FrameCount.ToString(CultureInfo.InvariantCulture) + " 个顶层帧",
                detail: "Trailer 记录与 Body 实际不符");
        }

        ValidateBodyHash(data, headerLength, trailer);
        ReplayRound[] rounds = ParseIndex(data, trailer, body);
        return new ReplayContents(header, body.Frames, rounds, trailer);
    }

    private static void ValidateVersions(ReplayHeader header)
    {
        int protocolOffset = ReplayFormat.MagicSize + 2;
        if (header.ProtocolVersion != ProtocolVersion.Value)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.ProtocolVersion,
                protocolOffset,
                expected: ProtocolVersion.Value.ToString(CultureInfo.InvariantCulture),
                actual: header.ProtocolVersion.ToString(CultureInfo.InvariantCulture));
        }

        int rulesOffset = protocolOffset + 2;
        if (header.RulesVersion != RulesVersion.Value)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.RulesVersion,
                rulesOffset,
                expected: RulesVersion.Value.ToString(CultureInfo.InvariantCulture),
                actual: header.RulesVersion.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static ReplayTrailer ReadTrailer(byte[] data, int headerLength)
    {
        int trailerOffset = data.Length - ReplayFormat.TrailerSize;
        ReadOnlySpan<byte> trailer = data.AsSpan(trailerOffset, ReplayFormat.TrailerSize);
        ulong indexOffset = BinaryPrimitives.ReadUInt64LittleEndian(trailer[..8]);
        uint indexLength = BinaryPrimitives.ReadUInt32LittleEndian(trailer.Slice(8, 4));
        uint frameCount = BinaryPrimitives.ReadUInt32LittleEndian(trailer.Slice(12, 4));
        ReadOnlyMemory<byte> finalStateHash = data.AsMemory(trailerOffset + 16, ReplayFormat.ContentHashSize);
        byte flags = trailer[48];
        ReadOnlyMemory<byte> bodyHash = data.AsMemory(trailerOffset + 49, ReplayFormat.ContentHashSize);

        if (indexOffset > (ulong)trailerOffset || (long)indexOffset + indexLength != trailerOffset)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.TrailerBounds,
                trailerOffset,
                expected: "indexOffset + indexLength == " + trailerOffset,
                actual: indexOffset.ToString(CultureInfo.InvariantCulture) + " + " + indexLength.ToString(CultureInfo.InvariantCulture));
        }

        if ((long)indexOffset < headerLength)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.TrailerBounds,
                trailerOffset,
                expected: "indexOffset >= " + headerLength + "（Header 末尾）",
                actual: indexOffset.ToString(CultureInfo.InvariantCulture));
        }

        return new ReplayTrailer((long)indexOffset, (int)indexLength, frameCount, finalStateHash, flags, bodyHash);
    }

    private static ReplayBody ParseBody(byte[] data, int bodyStart, long indexOffset)
    {
        // 轻扫批头统计顶层帧数与总记录数，一次精准分配目标数组，避免 List 倍增扩容的临时堆浪费。
        int estimatedFrames = 0;
        int estimatedRecords = 0;
        long scanPos = bodyStart;
        while (scanPos + 4 <= indexOffset)
        {
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)scanPos, 4));
            if (len < ReplayFormat.MinFrameLength || len > ReplayFormat.MaxFrameLength || scanPos + 4 + len > indexOffset)
            {
                break;
            }

            if (data[(int)scanPos + 4] == ReplayFormat.SyncBatchFrameType && len >= 11)
            {
                estimatedRecords += BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)scanPos + 5 + 8, 2));
            }

            estimatedFrames++;
            scanPos += 4 + len;
        }

        List<ReplayFrame> frames = new(estimatedRecords);
        long[] frameOffsets = estimatedFrames > 0 ? new long[estimatedFrames] : [];
        List<long>? overflowOffsets = null;
        long position = bodyStart;
        int frameIndex = 0;
        long expectedSeq = 1;

        while (position < indexOffset)
        {
            long remaining = indexOffset - position;
            if (remaining < 4)
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.FrameLength,
                    position,
                    expected: ">= 4 字节的帧长前缀",
                    actual: remaining + " 字节",
                    detail: "帧长前缀越过 Index 起点");
            }

            uint length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)position, 4));
            if (length < ReplayFormat.MinFrameLength || length > ReplayFormat.MaxFrameLength)
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.FrameLength,
                    position,
                    expected: "[" + ReplayFormat.MinFrameLength + ", " + ReplayFormat.MaxFrameLength + "]",
                    actual: length.ToString(CultureInfo.InvariantCulture));
            }

            long frameEnd = position + 4 + length;
            if (frameEnd > indexOffset)
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.FrameLength,
                    position,
                    expected: "帧尾 <= " + indexOffset + "（Index 起点）",
                    actual: frameEnd.ToString(CultureInfo.InvariantCulture));
            }

            int typeOffset = (int)position + 4;
            byte type = data[typeOffset];
            if (type != ReplayFormat.SyncBatchFrameType)
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.FrameType,
                    typeOffset,
                    expected: "顶层同步批 0x" + ReplayFormat.SyncBatchFrameType.ToString("X2", CultureInfo.InvariantCulture),
                    actual: "0x" + type.ToString("X2", CultureInfo.InvariantCulture));
            }

            if (frameIndex < frameOffsets.Length)
            {
                frameOffsets[frameIndex] = position - bodyStart;
            }
            else
            {
                overflowOffsets ??= [.. frameOffsets];
                overflowOffsets.Add(position - bodyStart);
            }

            ReplaySyncCodec.DecodeBatch(
                data,
                typeOffset + 1,
                (int)length - 1,
                frameIndex,
                ref expectedSeq,
                frames);

            position = frameEnd;
            frameIndex++;
        }

        long[] finalOffsets = overflowOffsets is not null
            ? overflowOffsets.ToArray()
            : frameIndex == frameOffsets.Length
                ? frameOffsets
                : frameOffsets[..frameIndex];
        return new ReplayBody(frames.ToArray(), finalOffsets, frameIndex);
    }

    private static void ValidateBodyHash(byte[] data, int bodyStart, ReplayTrailer trailer)
    {
        int bodyLength = (int)(trailer.IndexOffset - bodyStart);
        byte[] actual = SHA256.HashData(data.AsSpan(bodyStart, bodyLength));
        if (!actual.AsSpan().SequenceEqual(trailer.BodyHash.Span))
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.BodyHash,
                bodyStart,
                expected: Convert.ToHexString(trailer.BodyHash.Span),
                actual: Convert.ToHexString(actual),
                detail: "Body 段 " + bodyLength + " 字节的 SHA-256 与 Trailer 记录不符");
        }
    }

    private static ReplayRound[] ParseIndex(byte[] data, ReplayTrailer trailer, ReplayBody body)
    {
        int indexOffset = (int)trailer.IndexOffset;
        int indexLength = trailer.IndexLength;
        if (indexLength < ReplayFormat.IndexFixedSize)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.IndexBounds,
                indexOffset,
                expected: "indexLength >= " + ReplayFormat.IndexFixedSize,
                actual: indexLength.ToString(CultureInfo.InvariantCulture));
        }

        byte roundsCount = data[indexOffset];
        if (roundsCount > ReplayFormat.MaxRounds)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.IndexBounds,
                indexOffset,
                expected: "roundsCount <= " + ReplayFormat.MaxRounds,
                actual: roundsCount.ToString(CultureInfo.InvariantCulture));
        }

        int expectedLength = ReplayFormat.IndexFixedSize + (roundsCount * ReplayFormat.IndexEntrySize);
        if (indexLength != expectedLength)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.IndexBounds,
                indexOffset,
                expected: "indexLength == " + expectedLength + "（3 + 34 × " + roundsCount + "）",
                actual: indexLength.ToString(CultureInfo.InvariantCulture));
        }

        ReplayRound[] rounds = new ReplayRound[roundsCount];
        int cursor = indexOffset + 1;
        for (int index = 0; index < roundsCount; index++)
        {
            int entryOffset = cursor;
            byte roundNo = data[entryOffset];
            long startTick = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(entryOffset + 1, 8));
            ulong firstFrameOffset = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(entryOffset + 9, 8));
            sbyte winnerSeat = unchecked((sbyte)data[entryOffset + 17]);
            int[] scoreDelta = new int[ReplayFormat.SeatCount];
            for (int seat = 0; seat < scoreDelta.Length; seat++)
            {
                scoreDelta[seat] = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(entryOffset + 18 + (seat * 4), 4));
            }

            if (firstFrameOffset > long.MaxValue || !body.FrameOffsets.AsSpan().Contains((long)firstFrameOffset))
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.IndexBounds,
                    entryOffset + 9,
                    expected: "firstFrameOffset 指向顶层帧头",
                    actual: firstFrameOffset.ToString(CultureInfo.InvariantCulture));
            }

            rounds[index] = new ReplayRound(roundNo, startTick, winnerSeat, scoreDelta);
            cursor += ReplayFormat.IndexEntrySize;
        }

        ushort checkpointsCount = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(cursor, 2));
        if (checkpointsCount != 0)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.IndexBounds,
                cursor,
                expected: "checkpointsCount == 0",
                actual: checkpointsCount.ToString(CultureInfo.InvariantCulture));
        }

        return rounds;
    }
}
