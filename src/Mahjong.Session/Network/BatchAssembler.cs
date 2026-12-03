using Mahjong.Core.Protocol;
using Mahjong.Session.Sync;

namespace Mahjong.Session.Network;

/// <summary>
/// 一批待编码的 <c>SyncBatch</c> 记录：批头与严格连续序号的线缆记录数组。
/// <see cref="SeqBase"/> + i 即第 i 条记录在该连接视角流中的序号（流内 &gt;= 1）。
/// </summary>
/// <param name="Tick">本批所属权威逻辑 tick。</param>
/// <param name="SeqBase">本批第一条记录的视角流序号。</param>
/// <param name="Records">批内待编码的线缆记录（1..65535 条）。</param>
internal readonly record struct SyncBatchPlan(long Tick, long SeqBase, SyncBatchRecord[] Records)
{
    /// <summary>批内记录数。</summary>
    internal ushort Count => (ushort)Records.Length;
}

/// <summary>
/// <c>SyncBatch</c> 组批器：将单条视角流 <c>ISyncStream.Drain(lastSentSeq)</c> 或 <c>GetRecordsFrom(1)</c>
/// 取出的严格连续 <see cref="SyncRecord"/> 序列按帧字节上限（64KB）切批；空输入不产批。
/// 发现序号不连续时立即抛 <see cref="InvalidOperationException"/>（每流独立连续 1..N，绝无合法跳号）。
/// </summary>
internal static class BatchAssembler
{
    /// <summary>单批记录区可用字节上限（不含 5B 帧头与 18B 批头）。</summary>
    internal const int MaxRecordsPayloadBytes = SyncBatchCodec.MaxRecordsPayloadBytes;

    /// <summary>
    /// 将同一视角流的一段连续同步记录组装为一个或多个 <see cref="SyncBatchPlan"/>。
    /// </summary>
    /// <param name="tick">本批所属权威逻辑 tick。</param>
    /// <param name="records">按 <see cref="SyncRecord.Seq"/> 严格连续递增的同步记录；空列表返回空批列表。</param>
    /// <returns>可逐批交 <see cref="SyncBatchCodec.WriteFrame"/> 编码的批计划。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tick"/> 为负。</exception>
    /// <exception cref="InvalidOperationException">记录序号不连续或小于 1。</exception>
    internal static IReadOnlyList<SyncBatchPlan> Assemble(long tick, IReadOnlyList<SyncRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentOutOfRangeException.ThrowIfNegative(tick);

        if (records.Count == 0)
        {
            return Array.Empty<SyncBatchPlan>();
        }

        List<SyncBatchPlan> plans = [];
        List<SyncBatchRecord> current = [];
        long batchSeqBase = 0;
        long previousSeq = 0;
        int currentBytes = 0;

        for (int index = 0; index < records.Count; index++)
        {
            SyncRecord record = records[index];
            if (record.Seq <= 0)
            {
                throw new InvalidOperationException($"流内 SyncRecord.Seq 必须 >= 1，实际 {record.Seq}。");
            }

            if (index > 0 && record.Seq != previousSeq + 1)
            {
                throw new InvalidOperationException($"视角流序号出现非法跳号：期望 {previousSeq + 1}，实际 {record.Seq}。");
            }

            SyncBatchRecord wire = ToWireRecord(in record);
            int recordBytes = SyncBatchCodec.GetEncodedRecordSize(wire.Kind);

            if (current.Count > 0
                && (currentBytes + recordBytes > MaxRecordsPayloadBytes || current.Count == ushort.MaxValue))
            {
                plans.Add(new SyncBatchPlan(tick, batchSeqBase, [.. current]));
                current.Clear();
                currentBytes = 0;
            }

            if (current.Count == 0)
            {
                batchSeqBase = record.Seq;
            }

            current.Add(wire);
            currentBytes += recordBytes;
            previousSeq = record.Seq;
        }

        if (current.Count > 0)
        {
            plans.Add(new SyncBatchPlan(tick, batchSeqBase, [.. current]));
        }

        return plans;
    }

    /// <summary>将会话层 <see cref="SyncRecord"/> 转换为协议层 <see cref="SyncBatchRecord"/>。</summary>
    internal static SyncBatchRecord ToWireRecord(in SyncRecord record) => record.Kind switch
    {
        SyncKind.SyncValue => SyncBatchRecord.ForSyncValue(
            (byte)record.SyncValue.Tag,
            record.SyncValue.Value,
            record.SyncValue.AuthorityTick),
        SyncKind.CardReveal => SyncBatchRecord.ForCardReveal(
            record.CardReveal.Zone,
            record.CardReveal.Seat,
            record.CardReveal.Slot,
            record.CardReveal.TileId,
            (byte)record.CardReveal.Reason),
        SyncKind.ActionAnswer => SyncBatchRecord.ForActionAnswer(
            record.ActionAnswer.DecisionId,
            record.ActionAnswer.Seat,
            record.ActionAnswer.Verb,
            record.ActionAnswer.Slot,
            record.ActionAnswer.AuthorityTick),
        SyncKind.SeatControl => SyncBatchRecord.ForSeatControl(
            (byte)record.SeatControl.ControlKind,
            record.SeatControl.Seat,
            record.SeatControl.Value),
        _ => throw new ArgumentOutOfRangeException(nameof(record), record.Kind, "未定义的 SyncKind。"),
    };

    /// <summary>将协议层 <see cref="SyncBatchRecord"/> 与序号还原为会话层 <see cref="SyncRecord"/>。</summary>
    internal static SyncRecord FromWireRecord(in SyncBatchRecord wire, long seq) => wire.Kind switch
    {
        SyncBatchRecordKind.SyncValue => SyncRecord.FromSyncValue(
            new SyncValuePayload((SyncTag)wire.Tag, wire.Value, wire.AuthorityTick),
            seq),
        SyncBatchRecordKind.CardReveal => SyncRecord.FromCardReveal(
            new CardRevealPayload(wire.Zone, wire.Seat, wire.Slot, wire.TileId, (RevealReason)wire.Reason),
            seq),
        SyncBatchRecordKind.ActionAnswer => SyncRecord.FromActionAnswer(
            new ActionAnswerPayload(wire.DecisionId, wire.Seat, wire.Verb, wire.Slot, wire.AuthorityTick),
            seq),
        SyncBatchRecordKind.SeatControl => SyncRecord.FromSeatControl(
            new SeatControlPayload((SeatControlKind)wire.ControlKind, wire.Seat, wire.ControlValue),
            seq),
        _ => throw new ArgumentOutOfRangeException(nameof(wire), wire.Kind, "未定义的 SyncBatchRecordKind。"),
    };
}
