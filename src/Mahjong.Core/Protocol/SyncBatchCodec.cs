using System.Buffers.Binary;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;

namespace Mahjong.Core.Protocol;

/// <summary>
/// <c>SyncBatch</c> 批内四类同步原语的线缆类型码（D25），数值与 <c>SyncKind</c> 一一对应。
/// </summary>
public enum SyncBatchRecordKind : byte
{
    /// <summary>权威同步标量：<c>[u8 tag][i64 value][i64 authorityTick]</c>（17B）。</summary>
    SyncValue = 1,

    /// <summary>牌面身份揭示：<c>[u8 zone][u8 seat][u16 slot][u16 tileId][u8 reason]</c>（7B）。</summary>
    CardReveal = 2,

    /// <summary>决策点权威裁决（不含 tileId）：<c>[i64 decisionId][u8 seat][u8 verb][u16 slot][i64 authorityTick]</c>（20B）。</summary>
    ActionAnswer = 3,

    /// <summary>座位状态或追帧控制：<c>[u8 controlKind][u8 seat][u8 value]</c>（3B）。</summary>
    SeatControl = 4,
}

/// <summary><c>SyncBatch</c> 批内 <see cref="SyncBatchRecordKind.SeatControl"/> 的子类型码。</summary>
public static class SyncSeatControlKinds
{
    /// <summary>座位状态（Online=0 / Grace=1 / Bot=2 / Offline=3）。</summary>
    public const byte SeatState = 1;

    /// <summary>重连或观战追帧的表现层静默开关（Detached=0 / Attached=1），带外下发（<c>seqBase = 0</c>）。</summary>
    public const byte UiAttachMode = 2;
}

/// <summary>
/// <c>SyncBatch</c> 帧批头（18 字节小端）：<c>[i64 tick][i64 seqBase][u16 count]</c>。
/// 流内批的 <see cref="SeqBase"/> 为本连接视角流的严格连续序号（1..N），带外 <c>UiAttachMode</c> 控制批为 0。
/// </summary>
/// <param name="Tick">本批所属权威逻辑 tick（非负）。</param>
/// <param name="SeqBase">本批首条记录的视角流序号（流内 &gt;= 1；带外追帧控制批为 0）。</param>
/// <param name="Count">批内记录条数（1..65535）。</param>
public readonly record struct SyncBatchHeader(long Tick, long SeqBase, ushort Count);

/// <summary>
/// <c>SyncBatch</c> 批内的单条紧凑线缆记录（值类型、零反射、AOT 安全）。
/// </summary>
public readonly record struct SyncBatchRecord
{
    private SyncBatchRecord(
        SyncBatchRecordKind kind,
        byte field1,
        byte field2,
        byte field3,
        ushort ushort1,
        ushort ushort2,
        long long1,
        long long2)
    {
        Kind = kind;
        Field1 = field1;
        Field2 = field2;
        Field3 = field3;
        UShort1 = ushort1;
        UShort2 = ushort2;
        Long1 = long1;
        Long2 = long2;
    }

    /// <summary>原语种类（1–4）。</summary>
    public SyncBatchRecordKind Kind { get; }

    private byte Field1 { get; }

    private byte Field2 { get; }

    private byte Field3 { get; }

    private ushort UShort1 { get; }

    private ushort UShort2 { get; }

    private long Long1 { get; }

    private long Long2 { get; }

    /// <summary><see cref="SyncBatchRecordKind.SyncValue"/>：闭集标签。</summary>
    public byte Tag => Field1;

    /// <summary><see cref="SyncBatchRecordKind.SyncValue"/>：标量值。</summary>
    public long Value => Long1;

    /// <summary><see cref="SyncBatchRecordKind.SyncValue"/> / <see cref="SyncBatchRecordKind.ActionAnswer"/>：权威 tick。</summary>
    public long AuthorityTick => Long2;

    /// <summary><see cref="SyncBatchRecordKind.CardReveal"/>：目标牌区（非 Wall）。</summary>
    public ZoneKind Zone => (ZoneKind)Field1;

    /// <summary>目标座位（0–3 或 <see cref="ZoneId.PublicSeat"/>）。</summary>
    public byte Seat => Field2;

    /// <summary><see cref="SyncBatchRecordKind.CardReveal"/> / <see cref="SyncBatchRecordKind.ActionAnswer"/>：槽位下标。</summary>
    public ushort Slot => UShort1;

    /// <summary><see cref="SyncBatchRecordKind.CardReveal"/>：物理牌 id（1–136）。</summary>
    public ushort TileId => UShort2;

    /// <summary><see cref="SyncBatchRecordKind.CardReveal"/>：揭示原因（1–7）。</summary>
    public byte Reason => Field3;

    /// <summary><see cref="SyncBatchRecordKind.ActionAnswer"/>：同构决策点编号。</summary>
    public long DecisionId => Long1;

    /// <summary><see cref="SyncBatchRecordKind.ActionAnswer"/>：裁决动词（1–5）。</summary>
    public CommandVerb Verb => (CommandVerb)Field1;

    /// <summary><see cref="SyncBatchRecordKind.SeatControl"/>：控制子类型（<see cref="SyncSeatControlKinds"/>）。</summary>
    public byte ControlKind => Field1;

    /// <summary><see cref="SyncBatchRecordKind.SeatControl"/>：状态或静默开关值。</summary>
    public byte ControlValue => Field3;

    /// <summary>构造 <see cref="SyncBatchRecordKind.SyncValue"/> 记录。</summary>
    public static SyncBatchRecord ForSyncValue(byte tag, long value, long authorityTick) =>
        new(SyncBatchRecordKind.SyncValue, tag, 0, 0, 0, 0, value, authorityTick);

    /// <summary>构造 <see cref="SyncBatchRecordKind.CardReveal"/> 记录。</summary>
    public static SyncBatchRecord ForCardReveal(ZoneKind zone, byte seat, ushort slot, ushort tileId, byte reason) =>
        new(SyncBatchRecordKind.CardReveal, (byte)zone, seat, reason, slot, tileId, 0, 0);

    /// <summary>构造 <see cref="SyncBatchRecordKind.ActionAnswer"/> 记录（不含 tileId）。</summary>
    public static SyncBatchRecord ForActionAnswer(long decisionId, byte seat, CommandVerb verb, ushort slot, long authorityTick) =>
        new(SyncBatchRecordKind.ActionAnswer, (byte)verb, seat, 0, slot, 0, decisionId, authorityTick);

    /// <summary>构造 <see cref="SyncBatchRecordKind.SeatControl"/> 记录。</summary>
    public static SyncBatchRecord ForSeatControl(byte controlKind, byte seat, byte value) =>
        new(SyncBatchRecordKind.SeatControl, controlKind, seat, value, 0, 0, 0, 0);
}

/// <summary>
/// <c>SyncBatch</c> 手写小端二进制编解码器（AOT 安全、零反射）：
/// <c>[u32 length][u8 type = 0x23][i64 tick][i64 seqBase][u16 count][record_0 ... record_{count-1}]</c>。
/// 坏帧、截断、尾随字节与非法字段一律在解码时返回 <c>false</c> 由宿主断开连接。
/// </summary>
public static class SyncBatchCodec
{
    /// <summary>批头定长：tick 8B + seqBase 8B + count 2B = 18 字节。</summary>
    public const int HeaderPayloadBytes = (2 * sizeof(long)) + sizeof(ushort);

    /// <summary>单批记录区可用字节上限（不含帧头与 18B 批头）。</summary>
    public const int MaxRecordsPayloadBytes = FrameCodec.MaxPayloadBytes - HeaderPayloadBytes;

    /// <summary><see cref="SyncBatchRecordKind.SyncValue"/> 载荷字节数（不含 1B kind）。</summary>
    public const int SyncValuePayloadBytes = 1 + 8 + 8;

    /// <summary><see cref="SyncBatchRecordKind.CardReveal"/> 载荷字节数（不含 1B kind）。</summary>
    public const int CardRevealPayloadBytes = 1 + 1 + 2 + 2 + 1;

    /// <summary><see cref="SyncBatchRecordKind.ActionAnswer"/> 载荷字节数（不含 1B kind，不含 tileId）。</summary>
    public const int ActionAnswerPayloadBytes = 8 + 1 + 1 + 2 + 8;

    /// <summary><see cref="SyncBatchRecordKind.SeatControl"/> 载荷字节数（不含 1B kind）。</summary>
    public const int SeatControlPayloadBytes = 1 + 1 + 1;

    private const byte MaxRevealReason = 8;
    private const byte MaxSeatStateValue = 3;
    private const byte SyncTagBanker = 1;
    private const byte SyncTagReplaySeed = 2;
    private const ushort MinTileId = 1;
    private const ushort MaxTileId = 136;

    /// <summary>返回指定记录种类编码后的字节数（含 1B kind 前缀）。</summary>
    public static int GetEncodedRecordSize(SyncBatchRecordKind kind) => kind switch
    {
        SyncBatchRecordKind.SyncValue => 1 + SyncValuePayloadBytes,
        SyncBatchRecordKind.CardReveal => 1 + CardRevealPayloadBytes,
        SyncBatchRecordKind.ActionAnswer => 1 + ActionAnswerPayloadBytes,
        SyncBatchRecordKind.SeatControl => 1 + SeatControlPayloadBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "未知 SyncBatchRecordKind。"),
    };

    /// <summary>计算一批记录的 payload 总字节数（18B 批头 + 所有记录）。</summary>
    public static int GetPayloadSize(ReadOnlySpan<SyncBatchRecord> records)
    {
        int total = HeaderPayloadBytes;
        for (int index = 0; index < records.Length; index++)
        {
            total += GetEncodedRecordSize(records[index].Kind);
        }

        return total;
    }

    /// <summary>计算完整 <c>SyncBatch</c> 帧字节数（5B 帧壳 + payload）。</summary>
    public static int GetFrameSize(ReadOnlySpan<SyncBatchRecord> records) =>
        FrameCodec.HeaderBytes + GetPayloadSize(records);

    /// <summary>
    /// 写出完整 <c>SyncBatch</c> 帧（帧头 + 批头 + 记录体）。
    /// </summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <param name="header">批头；<see cref="SyncBatchHeader.Count"/> 必须等于 <paramref name="records"/> 长度。</param>
    /// <param name="records">待编码记录（1..65535 条）。</param>
    /// <returns>写出的整帧字节数。</returns>
    public static int WriteFrame(Span<byte> destination, in SyncBatchHeader header, ReadOnlySpan<SyncBatchRecord> records)
    {
        ValidateWriteInputs(in header, records);
        int payloadLength = GetPayloadSize(records);
        if (payloadLength > FrameCodec.MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(records), payloadLength, "SyncBatch payload 超过 64KB 帧上限。");
        }

        int offset = FrameCodec.WriteHeader(destination, FrameTypes.SyncBatch, payloadLength);
        int writtenPayload = WritePayloadCore(destination[offset..], in header, records);
        return offset + writtenPayload;
    }

    /// <summary>
    /// 仅写出 <c>SyncBatch</c> 的 payload（不含 5B 帧壳）。
    /// </summary>
    public static int WritePayload(Span<byte> destination, in SyncBatchHeader header, ReadOnlySpan<SyncBatchRecord> records)
    {
        ValidateWriteInputs(in header, records);
        int payloadLength = GetPayloadSize(records);
        if (payloadLength > FrameCodec.MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(records), payloadLength, "SyncBatch payload 超过 64KB 帧上限。");
        }

        if (destination.Length < payloadLength)
        {
            throw new ArgumentException($"目标缓冲区至少需要 {payloadLength} 字节，实际 {destination.Length} 字节。", nameof(destination));
        }

        return WritePayloadCore(destination, in header, records);
    }

    /// <summary>
    /// 从完整帧字节解码 <c>SyncBatch</c>；校验帧壳、类型 <see cref="FrameTypes.SyncBatch"/> 与所有记录字段。
    /// </summary>
    public static bool TryReadFrame(
        ReadOnlySpan<byte> source,
        out SyncBatchHeader header,
        out SyncBatchRecord[] records)
    {
        header = default;
        records = Array.Empty<SyncBatchRecord>();
        if (!FrameCodec.TryReadFrame(source, out byte type, out ReadOnlySpan<byte> payload)
            || type != FrameTypes.SyncBatch)
        {
            return false;
        }

        return TryReadPayload(payload, out header, out records);
    }

    /// <summary>
    /// 解码 <c>SyncBatch</c> 的 payload（帧壳已由 <see cref="FrameCodec.TryReadFrame"/> 剥除）；
    /// 截断、尾随字节、未知原语种类、非法字段或 <c>ZoneKind.Wall</c> 揭示一律返回 <c>false</c>。
    /// </summary>
    public static bool TryReadPayload(
        ReadOnlySpan<byte> payload,
        out SyncBatchHeader header,
        out SyncBatchRecord[] records)
    {
        header = default;
        records = Array.Empty<SyncBatchRecord>();

        if (payload.Length < HeaderPayloadBytes)
        {
            return false;
        }

        long tick = BinaryPrimitives.ReadInt64LittleEndian(payload);
        long seqBase = BinaryPrimitives.ReadInt64LittleEndian(payload[8..]);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(payload[16..]);
        if (tick < 0 || seqBase < 0 || count == 0)
        {
            return false;
        }

        if (seqBase > 0 && seqBase > long.MaxValue - count + 1)
        {
            return false;
        }

        SyncBatchRecord[] parsed = new SyncBatchRecord[count];
        int cursor = HeaderPayloadBytes;
        for (int index = 0; index < count; index++)
        {
            if (cursor >= payload.Length)
            {
                return false;
            }

            byte rawKind = payload[cursor++];
            if (rawKind is < (byte)SyncBatchRecordKind.SyncValue or > (byte)SyncBatchRecordKind.SeatControl)
            {
                return false;
            }

            SyncBatchRecordKind kind = (SyncBatchRecordKind)rawKind;
            int needed = PayloadSizeOf(kind);
            if (payload.Length - cursor < needed)
            {
                return false;
            }

            ReadOnlySpan<byte> body = payload.Slice(cursor, needed);
            if (!TryParseRecord(kind, body, out SyncBatchRecord record))
            {
                return false;
            }

            bool isUiAttach = kind == SyncBatchRecordKind.SeatControl
                && record.ControlKind == SyncSeatControlKinds.UiAttachMode;
            if (seqBase == 0)
            {
                if (!isUiAttach)
                {
                    return false;
                }
            }
            else if (isUiAttach)
            {
                return false;
            }

            parsed[index] = record;
            cursor += needed;
        }

        if (cursor != payload.Length)
        {
            return false;
        }

        header = new SyncBatchHeader(tick, seqBase, count);
        records = parsed;
        return true;
    }

    private static int WritePayloadCore(Span<byte> destination, in SyncBatchHeader header, ReadOnlySpan<SyncBatchRecord> records)
    {
        BinaryPrimitives.WriteInt64LittleEndian(destination, header.Tick);
        BinaryPrimitives.WriteInt64LittleEndian(destination[8..], header.SeqBase);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[16..], header.Count);

        int cursor = HeaderPayloadBytes;
        for (int index = 0; index < records.Length; index++)
        {
            SyncBatchRecord record = records[index];
            destination[cursor++] = (byte)record.Kind;
            switch (record.Kind)
            {
                case SyncBatchRecordKind.SyncValue:
                    destination[cursor] = record.Tag;
                    BinaryPrimitives.WriteInt64LittleEndian(destination[(cursor + 1)..], record.Value);
                    BinaryPrimitives.WriteInt64LittleEndian(destination[(cursor + 9)..], record.AuthorityTick);
                    cursor += SyncValuePayloadBytes;
                    break;

                case SyncBatchRecordKind.CardReveal:
                    destination[cursor] = (byte)record.Zone;
                    destination[cursor + 1] = record.Seat;
                    BinaryPrimitives.WriteUInt16LittleEndian(destination[(cursor + 2)..], record.Slot);
                    BinaryPrimitives.WriteUInt16LittleEndian(destination[(cursor + 4)..], record.TileId);
                    destination[cursor + 6] = record.Reason;
                    cursor += CardRevealPayloadBytes;
                    break;

                case SyncBatchRecordKind.ActionAnswer:
                    BinaryPrimitives.WriteInt64LittleEndian(destination[cursor..], record.DecisionId);
                    destination[cursor + 8] = record.Seat;
                    destination[cursor + 9] = (byte)record.Verb;
                    BinaryPrimitives.WriteUInt16LittleEndian(destination[(cursor + 10)..], record.Slot);
                    BinaryPrimitives.WriteInt64LittleEndian(destination[(cursor + 12)..], record.AuthorityTick);
                    cursor += ActionAnswerPayloadBytes;
                    break;

                case SyncBatchRecordKind.SeatControl:
                    destination[cursor] = record.ControlKind;
                    destination[cursor + 1] = record.Seat;
                    destination[cursor + 2] = record.ControlValue;
                    cursor += SeatControlPayloadBytes;
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(records), record.Kind, "未知 SyncBatchRecordKind。");
            }
        }

        return cursor;
    }

    private static bool TryParseRecord(SyncBatchRecordKind kind, ReadOnlySpan<byte> body, out SyncBatchRecord record)
    {
        record = default;
        switch (kind)
        {
            case SyncBatchRecordKind.SyncValue:
            {
                byte tag = body[0];
                long value = BinaryPrimitives.ReadInt64LittleEndian(body[1..]);
                long authorityTick = BinaryPrimitives.ReadInt64LittleEndian(body[9..]);
                if (tag is not (SyncTagBanker or SyncTagReplaySeed) || authorityTick < 0)
                {
                    return false;
                }

                record = SyncBatchRecord.ForSyncValue(tag, value, authorityTick);
                return true;
            }

            case SyncBatchRecordKind.CardReveal:
            {
                byte rawZone = body[0];
                if (rawZone is < (byte)ZoneKind.Hand or > (byte)ZoneKind.Revealed)
                {
                    return false;
                }

                byte seat = body[1];
                if (!IsSeatOrPublic(seat))
                {
                    return false;
                }

                ushort slot = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                ushort tileId = BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
                if (tileId is < MinTileId or > MaxTileId)
                {
                    return false;
                }

                byte reason = body[6];
                if (reason is < 1 or > MaxRevealReason)
                {
                    return false;
                }

                record = SyncBatchRecord.ForCardReveal((ZoneKind)rawZone, seat, slot, tileId, reason);
                return true;
            }

            case SyncBatchRecordKind.ActionAnswer:
            {
                long decisionId = BinaryPrimitives.ReadInt64LittleEndian(body);
                byte seat = body[8];
                byte rawVerb = body[9];
                ushort slot = BinaryPrimitives.ReadUInt16LittleEndian(body[10..]);
                long authorityTick = BinaryPrimitives.ReadInt64LittleEndian(body[12..]);
                if (decisionId <= 0
                    || !IsSeatOrPublic(seat)
                    || rawVerb is < (byte)CommandVerb.Discard or > (byte)CommandVerb.Pass
                    || authorityTick < 0)
                {
                    return false;
                }

                record = SyncBatchRecord.ForActionAnswer(decisionId, seat, (CommandVerb)rawVerb, slot, authorityTick);
                return true;
            }

            case SyncBatchRecordKind.SeatControl:
            {
                byte controlKind = body[0];
                byte seat = body[1];
                byte value = body[2];
                if (controlKind == SyncSeatControlKinds.SeatState)
                {
                    if (seat >= GameState.PlayerCount || value > MaxSeatStateValue)
                    {
                        return false;
                    }
                }
                else if (controlKind == SyncSeatControlKinds.UiAttachMode)
                {
                    if (!IsSeatOrPublic(seat) || value > 1)
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }

                record = SyncBatchRecord.ForSeatControl(controlKind, seat, value);
                return true;
            }

            default:
                return false;
        }
    }

    private static void ValidateWriteInputs(in SyncBatchHeader header, ReadOnlySpan<SyncBatchRecord> records)
    {
        if (header.Tick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(header), header.Tick, "SyncBatch tick 不得为负。");
        }

        if (header.SeqBase < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(header), header.SeqBase, "SyncBatch seqBase 不得为负。");
        }

        if (records.IsEmpty || records.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(records), records.Length, "SyncBatch 记录数必须在 1–65535。");
        }

        if (header.Count != records.Length)
        {
            throw new ArgumentException($"批头 Count ({header.Count}) 与记录数 ({records.Length}) 不一致。", nameof(header));
        }

        if (header.SeqBase > 0 && header.SeqBase > long.MaxValue - records.Length + 1)
        {
            throw new ArgumentOutOfRangeException(nameof(header), header.SeqBase, "SyncBatch seqBase 溢出。");
        }

        for (int index = 0; index < records.Length; index++)
        {
            SyncBatchRecord record = records[index];
            ValidateRecordForWrite(in record, header.SeqBase);
        }
    }

    private static void ValidateRecordForWrite(in SyncBatchRecord record, long seqBase)
    {
        bool isUiAttach = record.Kind == SyncBatchRecordKind.SeatControl
            && record.ControlKind == SyncSeatControlKinds.UiAttachMode;
        if (seqBase == 0 && !isUiAttach)
        {
            throw new ArgumentException("seqBase = 0 仅允许承载 UiAttachMode 控制记录。", nameof(record));
        }

        if (seqBase > 0 && isUiAttach)
        {
            throw new ArgumentException("UiAttachMode 控制记录为带外帧，seqBase 必须为 0。", nameof(record));
        }

        switch (record.Kind)
        {
            case SyncBatchRecordKind.SyncValue:
                if (record.Tag is not (SyncTagBanker or SyncTagReplaySeed) || record.AuthorityTick < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(record), "SyncValue 字段非法。");
                }

                break;

            case SyncBatchRecordKind.CardReveal:
                if ((byte)record.Zone is < (byte)ZoneKind.Hand or > (byte)ZoneKind.Revealed
                    || !IsSeatOrPublic(record.Seat)
                    || record.TileId is < MinTileId or > MaxTileId
                    || record.Reason is < 1 or > MaxRevealReason)
                {
                    throw new ArgumentOutOfRangeException(nameof(record), "CardReveal 字段非法。");
                }

                break;

            case SyncBatchRecordKind.ActionAnswer:
                if (record.DecisionId <= 0
                    || !IsSeatOrPublic(record.Seat)
                    || (byte)record.Verb is < (byte)CommandVerb.Discard or > (byte)CommandVerb.Pass
                    || record.AuthorityTick < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(record), "ActionAnswer 字段非法。");
                }

                break;

            case SyncBatchRecordKind.SeatControl:
                if (record.ControlKind == SyncSeatControlKinds.SeatState)
                {
                    if (record.Seat >= GameState.PlayerCount || record.ControlValue > MaxSeatStateValue)
                    {
                        throw new ArgumentOutOfRangeException(nameof(record), "SeatControl(SeatState) 字段非法。");
                    }
                }
                else if (record.ControlKind == SyncSeatControlKinds.UiAttachMode)
                {
                    if (!IsSeatOrPublic(record.Seat) || record.ControlValue > 1)
                    {
                        throw new ArgumentOutOfRangeException(nameof(record), "SeatControl(UiAttachMode) 字段非法。");
                    }
                }
                else
                {
                    throw new ArgumentOutOfRangeException(nameof(record), "未知 SeatControlKind。");
                }

                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(record), record.Kind, "未知 SyncBatchRecordKind。");
        }
    }

    private static int PayloadSizeOf(SyncBatchRecordKind kind) => kind switch
    {
        SyncBatchRecordKind.SyncValue => SyncValuePayloadBytes,
        SyncBatchRecordKind.CardReveal => CardRevealPayloadBytes,
        SyncBatchRecordKind.ActionAnswer => ActionAnswerPayloadBytes,
        SyncBatchRecordKind.SeatControl => SeatControlPayloadBytes,
        _ => 0,
    };

    private static bool IsSeatOrPublic(byte seat) =>
        seat < GameState.PlayerCount || seat == ZoneId.PublicSeat;
}
