using Mahjong.Core.Rules;

namespace Mahjong.Session.Sync;

/// <summary>
/// 镜像端非阻塞同步通道：按视角消费来自权威流的四类同步原语。
/// 不可见的私有揭示直接返回 <c>true</c> 与 <see cref="Tile.Unknown"/>；可见但未到达返回 <c>false</c> 让协程 <c>WaitUntil</c>；
/// 队头字段或流序号不连续时立即抛 <see cref="SyncStreamMismatchException"/>，绝不静默跳过。
/// 零本地时钟依赖、零线程阻塞。
/// </summary>
public sealed class MirrorSyncChannel : IMirrorSyncChannel
{
    private const ushort MaxPhysicalTileId = 136;

    private readonly Queue<SyncRecord> _records = new();
    private readonly Queue<SeatControlPayload> _seatControls = new();

    /// <summary>构造指定视角的镜像同步通道。</summary>
    /// <param name="viewer">本镜像观察视角（0–3 座、身份盲观战或 255 全景）。</param>
    public MirrorSyncChannel(SyncStreamViewer viewer)
    {
        Viewer = viewer;
    }

    /// <inheritdoc />
    public bool IsAuthority => false;

    /// <summary>本镜像的观察视角。</summary>
    public SyncStreamViewer Viewer { get; }

    /// <inheritdoc />
    public long CurrentAuthorityTick { get; private set; }

    /// <summary>最近入队的流序号（0 表示尚未入队任何带序号记录）。</summary>
    public long LastEnqueuedSeq { get; private set; }

    /// <summary>最近消费的流序号。</summary>
    public long LastAppliedSeq { get; private set; }

    /// <summary>队列中待消费的逻辑同步记录数（不含 <see cref="SyncKind.SeatControl"/>）。</summary>
    public int PendingCount => _records.Count;

    /// <summary>队列中待取出的座位控制记录数。</summary>
    public int PendingSeatControlCount => _seatControls.Count;

    /// <summary>
    /// 入队一条同步记录：带序号记录严格校验 <c>Seq == LastEnqueuedSeq + 1</c>，断号或乱序立即抛 <see cref="SyncStreamMismatchException"/>。
    /// <see cref="SyncKind.SeatControl"/> 路由至控制队列，不干扰主流程记录序列。
    /// </summary>
    /// <param name="record">待入队记录。</param>
    /// <exception cref="SyncStreamMismatchException">序号不连续或为负。</exception>
    public void Enqueue(SyncRecord record)
    {
        if (record.Seq < 0)
        {
            throw new SyncStreamMismatchException($"同步记录序号不得为负：{record.Seq}。");
        }

        if (record.Seq > 0)
        {
            long expectedSeq = LastEnqueuedSeq + 1;
            if (record.Seq != expectedSeq)
            {
                throw new SyncStreamMismatchException(
                    $"同步流序号不连续：期望 {expectedSeq}，实际 {record.Seq}（Kind={record.Kind}）。");
            }

            LastEnqueuedSeq = record.Seq;
        }
        else if (record.Kind != SyncKind.SeatControl)
        {
            // 允许测试在不关心流序号时构造 Seq==0 的原语记录，或在线带外 SeatControl。
        }

        if (record.Kind == SyncKind.SeatControl)
        {
            _seatControls.Enqueue(record.SeatControl);
            return;
        }

        _records.Enqueue(record);
    }

    /// <summary>按顺序入队一批记录，并可选同步批次头部的权威 tick。</summary>
    public void EnqueueBatch(IReadOnlyList<SyncRecord> records, long? authorityTick = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        for (int index = 0; index < records.Count; index++)
        {
            Enqueue(records[index]);
        }

        if (authorityTick is long tick && tick > CurrentAuthorityTick)
        {
            CurrentAuthorityTick = tick;
        }
    }

    /// <summary>从同视角 <see cref="ISyncStream"/> 拉取全部新记录并入队，返回本次拉取条数。</summary>
    public int PullFrom(ISyncStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.Viewer != Viewer)
        {
            throw new SyncStreamMismatchException(
                $"流视角不匹配：通道视角 {Viewer}，源流视角 {stream.Viewer}。");
        }

        IReadOnlyList<SyncRecord> records = stream.Drain(LastEnqueuedSeq);
        for (int index = 0; index < records.Count; index++)
        {
            Enqueue(records[index]);
        }

        return records.Count;
    }

    /// <inheritdoc />
    public bool TrySyncValue(SyncTag tag, long authorityValue, out long value)
    {
        if (tag is not (SyncTag.Banker or SyncTag.ReplaySeed))
        {
            throw new ArgumentOutOfRangeException(nameof(tag), tag, "SyncTag 不在闭集范围内。");
        }

        if (_records.Count == 0)
        {
            value = 0;
            return false;
        }

        SyncRecord head = _records.Peek();
        if (head.Kind != SyncKind.SyncValue)
        {
            throw new SyncStreamMismatchException(
                $"期望同步原语 {SyncKind.SyncValue}(Tag={tag})，实际队头为 {head.Kind}（Seq={head.Seq}）。");
        }

        if (head.SyncValue.Tag != tag)
        {
            throw new SyncStreamMismatchException(
                $"期望 SyncValue Tag={tag}，实际队头 Tag={head.SyncValue.Tag}（Seq={head.Seq}）。");
        }

        _records.Dequeue();
        AdvanceAppliedState(head.Seq, head.SyncValue.AuthorityTick);
        value = head.SyncValue.Value;
        return true;
    }

    /// <inheritdoc />
    public bool TrySyncReveal(
        ZoneKind zone,
        byte seat,
        int slot,
        Tile authorityTile,
        RevealReason reason,
        byte? privateViewerSeat,
        out Tile resolvedTile)
    {
        if ((uint)slot > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "槽位超出 ushort 范围。");
        }

        if (privateViewerSeat is byte viewerSeat && viewerSeat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(privateViewerSeat), viewerSeat, "私有观察座位必须在 0–3。");
        }

        // 不可见的私有揭示不会写入本视角流，直接返回未知牌哨兵，不消耗队头。
        if (!Viewer.CanSeeReveal(privateViewerSeat))
        {
            resolvedTile = Tile.Unknown;
            return true;
        }

        if (_records.Count == 0)
        {
            resolvedTile = Tile.Unknown;
            return false;
        }

        SyncRecord head = _records.Peek();
        if (head.Kind != SyncKind.CardReveal)
        {
            throw new SyncStreamMismatchException(
                $"期望同步原语 {SyncKind.CardReveal}(Zone={zone}, Seat={seat}, Slot={slot})，实际队头为 {head.Kind}（Seq={head.Seq}）。");
        }

        CardRevealPayload reveal = head.CardReveal;
        if (reveal.Zone != zone || reveal.Seat != seat || reveal.Slot != (ushort)slot)
        {
            throw new SyncStreamMismatchException(
                $"CardReveal 队头不匹配：期望 (Zone={zone}, Seat={seat}, Slot={slot})，实际 (Zone={reveal.Zone}, Seat={reveal.Seat}, Slot={reveal.Slot})（Seq={head.Seq}）。");
        }

        Tile resolved = ResolveTile(reveal.TileId, head.Seq);
        _records.Dequeue();
        AdvanceAppliedState(head.Seq, authorityTick: null);
        resolvedTile = resolved;
        return true;
    }

    /// <inheritdoc />
    public bool TrySyncRevealWithSlot(
        ZoneKind zone,
        byte seat,
        int authoritySlot,
        Tile authorityTile,
        RevealReason reason,
        out int resolvedSlot,
        out Tile resolvedTile)
    {
        if (_records.Count == 0)
        {
            resolvedSlot = -1;
            resolvedTile = Tile.Unknown;
            return false;
        }

        SyncRecord head = _records.Peek();
        if (head.Kind != SyncKind.CardReveal)
        {
            throw new SyncStreamMismatchException(
                $"期望同步原语 {SyncKind.CardReveal}(Zone={zone}, Seat={seat}, Reason={reason})，实际队头为 {head.Kind}（Seq={head.Seq}）。");
        }

        CardRevealPayload reveal = head.CardReveal;
        if (reveal.Zone != zone || reveal.Seat != seat || reveal.Reason != reason)
        {
            throw new SyncStreamMismatchException(
                $"CardReveal 队头不匹配：期望 (Zone={zone}, Seat={seat}, Reason={reason})，实际 (Zone={reveal.Zone}, Seat={reveal.Seat}, Reason={reveal.Reason})（Seq={head.Seq}）。");
        }

        Tile resolved = ResolveTile(reveal.TileId, head.Seq);
        _records.Dequeue();
        AdvanceAppliedState(head.Seq, authorityTick: null);
        resolvedSlot = reveal.Slot;
        resolvedTile = resolved;
        return true;
    }

    /// <inheritdoc />
    public bool TrySyncAnswer(long decisionId, in ActionAnswerPayload? authorityAnswer, out ActionAnswerPayload resolvedAnswer)
    {
        if (_records.Count == 0)
        {
            resolvedAnswer = default;
            return false;
        }

        SyncRecord head = _records.Peek();
        if (head.Kind != SyncKind.ActionAnswer)
        {
            throw new SyncStreamMismatchException(
                $"期望同步原语 {SyncKind.ActionAnswer}(DecisionId={decisionId})，实际队头为 {head.Kind}（Seq={head.Seq}）。");
        }

        if (head.ActionAnswer.DecisionId != decisionId)
        {
            throw new SyncStreamMismatchException(
                $"ActionAnswer 队头 DecisionId 不匹配：期望 {decisionId}，实际 {head.ActionAnswer.DecisionId}（Seq={head.Seq}）。");
        }

        _records.Dequeue();
        AdvanceAppliedState(head.Seq, head.ActionAnswer.AuthorityTick);
        resolvedAnswer = head.ActionAnswer;
        return true;
    }

    /// <inheritdoc />
    public void PublishSeatState(byte seat, SeatState state)
    {
        // 镜像端不产生权威座位状态。
    }

    /// <inheritdoc />
    public bool TryDequeueSeatControl(out SeatControlPayload control)
    {
        if (_seatControls.Count == 0)
        {
            control = default;
            return false;
        }

        control = _seatControls.Dequeue();
        return true;
    }

    private void AdvanceAppliedState(long seq, long? authorityTick)
    {
        if (seq > 0)
        {
            LastAppliedSeq = seq;
        }

        if (authorityTick is long tick && tick > CurrentAuthorityTick)
        {
            CurrentAuthorityTick = tick;
        }
    }

    /// <summary>按 v1 固定布局（1–136：万/筒/条 1–9、风 1–4、箭 1–3）将物理牌 id 还原为 <see cref="Tile"/>。</summary>
    private static Tile ResolveTile(ushort tileId, long seq)
    {
        if (tileId == Tile.UnknownId || tileId > MaxPhysicalTileId)
        {
            throw new SyncStreamMismatchException(
                $"CardReveal 携带非法物理牌 id {tileId}（Seq={seq}），有效范围为 1–{MaxPhysicalTileId}。");
        }

        ushort typeId = (ushort)((tileId - 1) / 4);
        TileType type = typeId switch
        {
            <= 8 => new TileType(typeId, SuitType.Character, (byte)(typeId + 1)),
            <= 17 => new TileType(typeId, SuitType.Dot, (byte)(typeId - 8)),
            <= 26 => new TileType(typeId, SuitType.Bamboo, (byte)(typeId - 17)),
            <= 30 => new TileType(typeId, SuitType.Wind, (byte)(typeId - 26)),
            _ => new TileType(typeId, SuitType.Dragon, (byte)(typeId - 30)),
        };
        return new Tile(tileId, type);
    }
}
