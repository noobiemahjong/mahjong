using System.Buffers.Binary;
using System.Globalization;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Session.Replay;

/// <summary>
/// 回放 v2 Body 同步批（<see cref="ReplayFormat.SyncBatchFrameType"/>）的手写小端二进制编解码器（零反射、AOT 安全）。
/// 布局：<c>authorityTick(8) + recordCount(2) + recordCount × [kind(1) + seq(8) + payload]</c>；
/// 其中 <see cref="SyncKind.SyncValue"/> 载荷 17B、<see cref="SyncKind.CardReveal"/> 7B、
/// <see cref="SyncKind.ActionAnswer"/> 20B、<see cref="SyncKind.SeatControl"/> 3B。
/// </summary>
internal static class ReplaySyncCodec
{
    private const int BatchHeaderSize = 8 + 2;
    private const int RecordHeaderSize = 1 + 8;
    private const int SyncValuePayloadSize = 1 + 8 + 8;
    private const int CardRevealPayloadSize = 1 + 1 + 2 + 2 + 1;
    private const int ActionAnswerPayloadSize = 8 + 1 + 1 + 2 + 8;
    private const int SeatControlPayloadSize = 1 + 1 + 1;

    /// <summary>将同一 tick 批的同步记录编码为批帧 payload（不含长度与顶层类型字节）。</summary>
    internal static byte[] EncodeBatch(long authorityTick, IReadOnlyList<SyncRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0 || records.Count > ushort.MaxValue)
        {
            throw new ArgumentException("批内记录数必须在 1–65535。", nameof(records));
        }

        int totalSize = BatchHeaderSize;
        for (int index = 0; index < records.Count; index++)
        {
            totalSize += RecordHeaderSize + PayloadSizeOf(records[index].Kind);
        }

        byte[] buffer = new byte[totalSize];
        Span<byte> span = buffer;
        BinaryPrimitives.WriteInt64LittleEndian(span[..8], authorityTick);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(8, 2), (ushort)records.Count);

        int cursor = BatchHeaderSize;
        for (int index = 0; index < records.Count; index++)
        {
            SyncRecord record = records[index];
            span[cursor] = (byte)record.Kind;
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(cursor + 1, 8), record.Seq);
            cursor += RecordHeaderSize;

            switch (record.Kind)
            {
                case SyncKind.SyncValue:
                    span[cursor] = (byte)record.SyncValue.Tag;
                    BinaryPrimitives.WriteInt64LittleEndian(span.Slice(cursor + 1, 8), record.SyncValue.Value);
                    BinaryPrimitives.WriteInt64LittleEndian(span.Slice(cursor + 9, 8), record.SyncValue.AuthorityTick);
                    cursor += SyncValuePayloadSize;
                    break;

                case SyncKind.CardReveal:
                    span[cursor] = (byte)record.CardReveal.Zone;
                    span[cursor + 1] = record.CardReveal.Seat;
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(cursor + 2, 2), record.CardReveal.Slot);
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(cursor + 4, 2), record.CardReveal.TileId);
                    span[cursor + 6] = (byte)record.CardReveal.Reason;
                    cursor += CardRevealPayloadSize;
                    break;

                case SyncKind.ActionAnswer:
                    BinaryPrimitives.WriteInt64LittleEndian(span.Slice(cursor, 8), record.ActionAnswer.DecisionId);
                    span[cursor + 8] = record.ActionAnswer.Seat;
                    span[cursor + 9] = (byte)record.ActionAnswer.Verb;
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(cursor + 10, 2), record.ActionAnswer.Slot);
                    BinaryPrimitives.WriteInt64LittleEndian(span.Slice(cursor + 12, 8), record.ActionAnswer.AuthorityTick);
                    cursor += ActionAnswerPayloadSize;
                    break;

                case SyncKind.SeatControl:
                    span[cursor] = (byte)record.SeatControl.ControlKind;
                    span[cursor + 1] = record.SeatControl.Seat;
                    span[cursor + 2] = record.SeatControl.Value;
                    cursor += SeatControlPayloadSize;
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(records), record.Kind, "未定义的同步原语种类。");
            }
        }

        return buffer;
    }

    /// <summary>
    /// 解码一个顶层同步批帧：校验记录数、原语种类、连续序号（1..N）、禁止 <see cref="ZoneKind.Wall"/> 牌墙揭示
    /// 与 <see cref="SeatControlKind.UiAttachMode"/> 控制帧。
    /// </summary>
    internal static void DecodeBatch(
        byte[] data,
        int payloadStart,
        int payloadLength,
        int frameIndex,
        ref long expectedSeq,
        List<ReplayFrame> output)
    {
        if (payloadLength < BatchHeaderSize)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.BatchMismatch,
                payloadStart,
                expected: ">= " + BatchHeaderSize + " 字节的同步批头",
                actual: payloadLength + " 字节");
        }

        ReadOnlySpan<byte> span = data.AsSpan(payloadStart, payloadLength);
        long authorityTick = BinaryPrimitives.ReadInt64LittleEndian(span[..8]);
        if (authorityTick < 0)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.BatchMismatch,
                payloadStart,
                expected: "authorityTick >= 0",
                actual: authorityTick.ToString(CultureInfo.InvariantCulture));
        }

        ushort declared = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(8, 2));
        if (declared == 0)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.BatchMismatch,
                payloadStart + 8,
                expected: "recordCount >= 1",
                actual: "0");
        }

        int cursor = BatchHeaderSize;
        for (int parsed = 0; parsed < declared; parsed++)
        {
            if (payloadLength - cursor < RecordHeaderSize)
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.BatchMismatch,
                    payloadStart + cursor,
                    expected: declared.ToString(CultureInfo.InvariantCulture) + " 条同步记录",
                    actual: parsed.ToString(CultureInfo.InvariantCulture) + " 条同步记录");
            }

            int recordOffset = payloadStart + cursor;
            byte rawKind = span[cursor];
            if (rawKind is < (byte)SyncKind.SyncValue or > (byte)SyncKind.SeatControl)
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.FrameType,
                    recordOffset,
                    expected: "SyncKind 1–4",
                    actual: "0x" + rawKind.ToString("X2", CultureInfo.InvariantCulture));
            }

            SyncKind kind = (SyncKind)rawKind;
            long seq = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(cursor + 1, 8));
            if (seq != expectedSeq)
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.BatchMismatch,
                    recordOffset + 1,
                    expected: "连续 Seq=" + expectedSeq.ToString(CultureInfo.InvariantCulture),
                    actual: "Seq=" + seq.ToString(CultureInfo.InvariantCulture));
            }

            cursor += RecordHeaderSize;
            int needed = PayloadSizeOf(kind);
            if (payloadLength - cursor < needed)
            {
                throw ReplayFormatException.At(
                    ReplayErrorKind.BatchMismatch,
                    payloadStart + cursor,
                    expected: needed.ToString(CultureInfo.InvariantCulture) + " 字节（" + kind + " 载荷）",
                    actual: (payloadLength - cursor).ToString(CultureInfo.InvariantCulture) + " 字节");
            }

            SyncRecord record = ReadPayload(span.Slice(cursor, needed), payloadStart + cursor, kind, seq);
            cursor += needed;
            expectedSeq++;
            output.Add(new ReplayFrame(frameIndex, authorityTick, record));
        }

        if (cursor != payloadLength)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.BatchMismatch,
                payloadStart + cursor,
                expected: declared.ToString(CultureInfo.InvariantCulture) + " 条记录共 " + cursor + " 字节",
                actual: payloadLength.ToString(CultureInfo.InvariantCulture) + " 字节",
                detail: "尾随 " + (payloadLength - cursor) + " 字节");
        }
    }

    private static SyncRecord ReadPayload(ReadOnlySpan<byte> payload, int offset, SyncKind kind, long seq) =>
        kind switch
        {
            SyncKind.SyncValue => ReadSyncValue(payload, offset, seq),
            SyncKind.CardReveal => ReadCardReveal(payload, offset, seq),
            SyncKind.ActionAnswer => ReadActionAnswer(payload, offset, seq),
            SyncKind.SeatControl => ReadSeatControl(payload, offset, seq),
            _ => throw ReplayFormatException.At(
                ReplayErrorKind.FrameType,
                offset,
                expected: "SyncKind 1–4",
                actual: kind.ToString()),
        };

    private static SyncRecord ReadSyncValue(ReadOnlySpan<byte> payload, int offset, long seq)
    {
        byte rawTag = payload[0];
        if (rawTag is not ((byte)SyncTag.Banker or (byte)SyncTag.ReplaySeed))
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.FrameType,
                offset,
                expected: "SyncTag 1–2",
                actual: rawTag.ToString(CultureInfo.InvariantCulture));
        }

        long value = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(1, 8));
        long authorityTick = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(9, 8));
        return SyncRecord.FromSyncValue(new SyncValuePayload((SyncTag)rawTag, value, authorityTick), seq);
    }

    private static SyncRecord ReadCardReveal(ReadOnlySpan<byte> payload, int offset, long seq)
    {
        ZoneKind zone = (ZoneKind)payload[0];
        if (zone == ZoneKind.Wall)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.FrameType,
                offset,
                expected: "非 Wall 牌区揭示（不下发未摸牌墙序）",
                actual: zone.ToString());
        }

        byte seat = payload[1];
        ushort slot = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2));
        ushort tileId = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(4, 2));
        RevealReason reason = (RevealReason)payload[6];
        return SyncRecord.FromCardReveal(new CardRevealPayload(zone, seat, slot, tileId, reason), seq);
    }

    private static SyncRecord ReadActionAnswer(ReadOnlySpan<byte> payload, int offset, long seq)
    {
        long decisionId = BinaryPrimitives.ReadInt64LittleEndian(payload[..8]);
        byte seat = payload[8];
        CommandVerb verb = (CommandVerb)payload[9];
        ushort slot = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(10, 2));
        long authorityTick = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(12, 8));
        return SyncRecord.FromActionAnswer(new ActionAnswerPayload(decisionId, seat, verb, slot, authorityTick), seq);
    }

    private static SyncRecord ReadSeatControl(ReadOnlySpan<byte> payload, int offset, long seq)
    {
        SeatControlKind controlKind = (SeatControlKind)payload[0];
        if (controlKind != SeatControlKind.SeatState)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.FrameType,
                offset,
                expected: "SeatControlKind.SeatState(1)（UiAttachMode 不入回放）",
                actual: ((byte)controlKind).ToString(CultureInfo.InvariantCulture));
        }

        byte seat = payload[1];
        byte value = payload[2];
        return SyncRecord.FromSeatControl(new SeatControlPayload(controlKind, seat, value), seq);
    }

    private static int PayloadSizeOf(SyncKind kind) => kind switch
    {
        SyncKind.SyncValue => SyncValuePayloadSize,
        SyncKind.CardReveal => CardRevealPayloadSize,
        SyncKind.ActionAnswer => ActionAnswerPayloadSize,
        SyncKind.SeatControl => SeatControlPayloadSize,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "未定义的同步原语种类。"),
    };
}
