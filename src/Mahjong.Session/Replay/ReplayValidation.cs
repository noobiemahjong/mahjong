using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Mahjong.Core.Protocol;
using Mahjong.Session.Stream;

namespace Mahjong.Session.Replay;

/// <summary>Trailer 81 字节的反读结果：Index 定位、顶层帧数、终态哈希、完成标志与 Body 摘要。</summary>
/// <param name="IndexOffset">Index 起点，相对文件头。</param>
/// <param name="IndexLength">Index 字节数，等于 3 + 34 × 局数。</param>
/// <param name="FrameCount">Body 顶层帧数，不含 Batch 子帧。</param>
/// <param name="FinalStateHash">终态哈希 32 字节。</param>
/// <param name="Flags">标志字节，bit0 为 completed。</param>
/// <param name="BodyHash">Body 起点到 Index 起点的 SHA-256，32 字节。</param>
internal readonly record struct ReplayTrailer(
    long IndexOffset,
    int IndexLength,
    long FrameCount,
    ReadOnlyMemory<byte> FinalStateHash,
    byte Flags,
    ReadOnlyMemory<byte> BodyHash)
{
    /// <summary>Trailer 的 bit0：整场正常收尾。</summary>
    internal bool IsCompleted => (Flags & 1) != 0;
}

/// <summary>Body 的解析结果：展开后的帧、顶层帧相对 Body 起点的偏移、顶层帧数。</summary>
internal sealed class ReplayBody
{
    /// <summary>创建 Body 解析结果。</summary>
    /// <param name="frames">按文件顺序展开的帧；同一 Batch 的子帧共享顶层帧序号。</param>
    /// <param name="frameOffsets">顶层帧的帧长字段相对 Body 起点的偏移。</param>
    /// <param name="frameCount">顶层帧数。</param>
    internal ReplayBody(ReplayFrame[] frames, long[] frameOffsets, int frameCount)
    {
        Frames = frames;
        FrameOffsets = frameOffsets;
        FrameCount = frameCount;
    }

    /// <summary>展开后的帧。</summary>
    internal ReplayFrame[] Frames { get; }

    /// <summary>顶层帧的帧长字段相对 Body 起点的偏移。</summary>
    internal long[] FrameOffsets { get; }

    /// <summary>顶层帧数。</summary>
    internal int FrameCount { get; }
}

/// <summary>一次完整结构校验的产物：Header、展开帧、局元数据与 Trailer。</summary>
internal sealed class ReplayContents
{
    /// <summary>创建校验产物。</summary>
    /// <param name="header">文件头。</param>
    /// <param name="frames">展开后的帧。</param>
    /// <param name="rounds">Index 记录的局元数据。</param>
    /// <param name="trailer">反读的 Trailer。</param>
    internal ReplayContents(ReplayHeader header, ReplayFrame[] frames, ReplayRound[] rounds, ReplayTrailer trailer)
    {
        Header = header;
        Frames = frames;
        Rounds = rounds;
        Trailer = trailer;
    }

    /// <summary>文件头。</summary>
    internal ReplayHeader Header { get; }

    /// <summary>展开后的帧。</summary>
    internal ReplayFrame[] Frames { get; }

    /// <summary>Index 记录的局元数据。</summary>
    internal ReplayRound[] Rounds { get; }

    /// <summary>反读的 Trailer。</summary>
    internal ReplayTrailer Trailer { get; }
}

/// <summary>
/// 回放文件的结构校验：长度与 Header、版本、Trailer 反读、Body 帧结构、Body 摘要与 Index。
/// 每个失败分类只在一处判定，异常消息统一带 offset、expected、actual；校验只读入参字节，不改写文件。
/// </summary>
internal static class ReplayValidation
{
    /// <summary>Batch 封包的顶层类型。</summary>
    private const byte BatchType = (byte)StreamEventKind.Batch;

    /// <summary>Deal 只作 Batch 子帧。</summary>
    private const byte DealType = (byte)StreamEventKind.Deal;

    /// <summary>事件类型的下界（RoundStarted）。</summary>
    private const byte FirstEventType = (byte)StreamEventKind.RoundStarted;

    /// <summary>事件类型的上界（HandCount）。</summary>
    private const byte LastEventType = (byte)StreamEventKind.HandCount;

    /// <summary>检查一整个回放文件的字节段。</summary>
    /// <param name="data">文件全部字节。</param>
    /// <returns>校验产物；调用方据 Trailer 暴露终态哈希与完成标志。</returns>
    /// <exception cref="ReplayFormatException">
    /// 任一结构校验失败：Truncated、Magic、FormatVersion、ProtocolVersion、RulesVersion、TrailerBounds、
    /// BodyHash、FrameCount、FrameLength、FrameType、BatchMismatch 或 IndexBounds。
    /// </exception>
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

    /// <summary>校验协议版本与规则版本；formatVersion 由 Header 解码负责。</summary>
    /// <param name="header">已解码的文件头。</param>
    /// <exception cref="ReplayFormatException">分类为 ProtocolVersion 或 RulesVersion。</exception>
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

    /// <summary>从文件尾反读 Trailer，并校验 indexOffset 与 indexLength 的等式及 Index 起点下界。</summary>
    /// <param name="data">文件全部字节。</param>
    /// <param name="headerLength">Header 字节数，即 Body 起点。</param>
    /// <returns>反读的 Trailer。</returns>
    /// <exception cref="ReplayFormatException">分类为 TrailerBounds。</exception>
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

    /// <summary>解析 Body 段：逐帧校验长度与类型，展开 Batch 子帧，并记录顶层帧偏移。</summary>
    /// <param name="data">文件全部字节。</param>
    /// <param name="bodyStart">Body 起点，即 Header 字节数。</param>
    /// <param name="indexOffset">Index 起点，Body 的上界。</param>
    /// <returns>Body 解析结果。</returns>
    /// <exception cref="ReplayFormatException">分类为 FrameLength、FrameType 或 BatchMismatch。</exception>
    private static ReplayBody ParseBody(byte[] data, int bodyStart, long indexOffset)
    {
        List<ReplayFrame> frames = [];
        List<long> frameOffsets = [];
        long position = bodyStart;
        int frameIndex = 0;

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
            frameOffsets.Add(position - bodyStart);
            if (type == BatchType)
            {
                ParseBatch(data, typeOffset + 1, (int)length - 1, frameIndex, frames);
            }
            else if (type >= FirstEventType && type <= LastEventType)
            {
                frames.Add(new ReplayFrame(
                    frameIndex,
                    (StreamEventKind)type,
                    data.AsMemory(typeOffset + 1, (int)length - 1)));
            }
            else
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.FrameType,
                    typeOffset,
                    expected: "顶层 0x01 或 0x10–0x1C",
                    actual: "0x" + type.ToString("X2", CultureInfo.InvariantCulture));
            }

            position = frameEnd;
            frameIndex++;
        }

        return new ReplayBody(frames.ToArray(), frameOffsets.ToArray(), frameIndex);
    }

    /// <summary>展开一个 Batch 封包：校验子帧类型与子帧数，并按事件 payload 布局切分。</summary>
    /// <param name="data">文件全部字节。</param>
    /// <param name="payloadStart">封包 payload 起点，指向 frameCount 首字节。</param>
    /// <param name="payloadLength">封包 payload 字节数。</param>
    /// <param name="frameIndex">所属顶层帧序号。</param>
    /// <param name="frames">展开帧的收集器。</param>
    /// <exception cref="ReplayFormatException">分类为 FrameType 或 BatchMismatch。</exception>
    private static void ParseBatch(byte[] data, int payloadStart, int payloadLength, int frameIndex, List<ReplayFrame> frames)
    {
        if (payloadLength < 2)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.BatchMismatch,
                payloadStart,
                expected: ">= 2 字节的 frameCount 前缀",
                actual: payloadLength + " 字节");
        }

        ushort declared = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(payloadStart, 2));
        if (declared == 0)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.BatchMismatch,
                payloadStart,
                expected: "frameCount >= 1",
                actual: "0");
        }

        int cursor = 2;
        int parsed = 0;
        while (parsed < declared)
        {
            if (cursor >= payloadLength)
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.BatchMismatch,
                    payloadStart + cursor,
                    expected: declared.ToString(CultureInfo.InvariantCulture) + " 个子帧",
                    actual: parsed.ToString(CultureInfo.InvariantCulture) + " 个子帧");
            }

            int typeOffset = payloadStart + cursor;
            byte type = data[typeOffset];
            if (!IsSubFrameType(type))
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.FrameType,
                    typeOffset,
                    expected: "子帧 0x03 或 0x10–0x1C",
                    actual: "0x" + type.ToString("X2", CultureInfo.InvariantCulture));
            }

            int subPayloadStart = typeOffset + 1;
            int available = payloadLength - cursor - 1;
            int subPayloadLength = MeasureSubFramePayload(data, subPayloadStart, available, type, typeOffset);
            frames.Add(new ReplayFrame(
                frameIndex,
                (StreamEventKind)type,
                data.AsMemory(subPayloadStart, subPayloadLength)));
            cursor += 1 + subPayloadLength;
            parsed++;
        }

        if (cursor != payloadLength)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.BatchMismatch,
                payloadStart + cursor,
                expected: declared.ToString(CultureInfo.InvariantCulture) + " 个子帧共 " + cursor + " 字节",
                actual: payloadLength.ToString(CultureInfo.InvariantCulture) + " 字节",
                detail: "尾随 " + (payloadLength - cursor) + " 字节");
        }
    }

    /// <summary>判断子帧类型是否可入回放：Deal 与 0x10–0x1C；HandSync 与未知类型拒读。</summary>
    /// <param name="type">子帧类型字节。</param>
    /// <returns>可展开为真。</returns>
    private static bool IsSubFrameType(byte type) =>
        type == DealType || (type >= FirstEventType && type <= LastEventType);

    /// <summary>按事件 payload 布局测量一个子帧的 payload 字节数；长度由种类与自带计数字段决定。</summary>
    /// <param name="data">文件全部字节。</param>
    /// <param name="start">payload 起点。</param>
    /// <param name="available">封包内剩余字节数。</param>
    /// <param name="type">子帧类型。</param>
    /// <param name="typeOffset">类型字节位置，供错误定位。</param>
    /// <returns>payload 字节数。</returns>
    /// <exception cref="ReplayFormatException">分类为 BatchMismatch（payload 不足或计数非法）。</exception>
    private static int MeasureSubFramePayload(byte[] data, int start, int available, byte type, int typeOffset)
    {
        int length;
        switch (type)
        {
            case (byte)StreamEventKind.Deal:
                RequireSubFrameBytes(available, 2, typeOffset, "Deal 头");
                length = 2 + (data[start + 1] * 2);
                break;
            case (byte)StreamEventKind.RoundStarted:
                length = 5;
                break;
            case (byte)StreamEventKind.TurnStarted:
                length = 9;
                break;
            case (byte)StreamEventKind.Drew:
                length = 7;
                break;
            case (byte)StreamEventKind.Discarded:
                length = 5;
                break;
            case (byte)StreamEventKind.Meld:
                RequireSubFrameBytes(available, 3, typeOffset, "Meld 头");
                length = 4 + (data[start + 2] * 2);
                break;
            case (byte)StreamEventKind.RequestOpened:
                length = 20;
                break;
            case (byte)StreamEventKind.RequestClosed:
            {
                RequireSubFrameBytes(available, 11, typeOffset, "RequestClosed 头");
                ushort answerLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(start + 9, 2));
                if (answerLength != 0 && answerLength != 5)
                {
                    throw ReplayFormatException.At(
                        ReplayErrorKind.BatchMismatch,
                        start + 9,
                        expected: "answerLength 0 或 5",
                        actual: answerLength.ToString(CultureInfo.InvariantCulture));
                }

                length = 11 + answerLength;
                break;
            }
            case (byte)StreamEventKind.RoundEnded:
                length = 19;
                break;
            case (byte)StreamEventKind.GameEnded:
                RequireSubFrameBytes(available, 21, typeOffset, "GameEnded 头");
                length = 21 + data[start + 20];
                break;
            case (byte)StreamEventKind.SeatStateChanged:
                length = 2;
                break;
            case (byte)StreamEventKind.HorseRevealed:
                length = 3;
                break;
            case (byte)StreamEventKind.Reveal:
                RequireSubFrameBytes(available, 2, typeOffset, "Reveal 头");
                length = 2 + (data[start + 1] * 2);
                break;
            case (byte)StreamEventKind.HandCount:
                length = 2;
                break;
            default:
                throw ReplayFormatException.At(
                    ReplayErrorKind.FrameType,
                    typeOffset,
                    expected: "子帧 0x03 或 0x10–0x1C",
                    actual: "0x" + type.ToString("X2", CultureInfo.InvariantCulture));
        }

        RequireSubFrameBytes(available, length, typeOffset, "子帧 payload");
        return length;
    }

    /// <summary>断言封包内剩余字节足够一个子帧段。</summary>
    /// <param name="available">封包内剩余字节数。</param>
    /// <param name="required">所需字节数。</param>
    /// <param name="offset">定位位置。</param>
    /// <param name="label">段名。</param>
    /// <exception cref="ReplayFormatException">分类为 BatchMismatch。</exception>
    private static void RequireSubFrameBytes(int available, int required, int offset, string label)
    {
        if (available < required)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.BatchMismatch,
                offset,
                expected: required.ToString(CultureInfo.InvariantCulture) + " 字节（" + label + "）",
                actual: available.ToString(CultureInfo.InvariantCulture) + " 字节");
        }
    }

    /// <summary>重算 Body 段 SHA-256，与 Trailer 记录的 32 字节逐字节比较。</summary>
    /// <param name="data">文件全部字节。</param>
    /// <param name="bodyStart">Body 起点。</param>
    /// <param name="trailer">反读的 Trailer。</param>
    /// <exception cref="ReplayFormatException">分类为 BodyHash。</exception>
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

    /// <summary>解析 Index：局数上限、长度等式、checkpoints 计数与 firstFrameOffset 的帧头归属。</summary>
    /// <param name="data">文件全部字节。</param>
    /// <param name="trailer">反读的 Trailer。</param>
    /// <param name="body">Body 解析结果，提供顶层帧偏移。</param>
    /// <returns>局元数据，顺序同文件。</returns>
    /// <exception cref="ReplayFormatException">分类为 IndexBounds。</exception>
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
