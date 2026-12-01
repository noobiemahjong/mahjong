using Godot;
using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Stream;

namespace Mahjong.Client.View;

/// <summary>
/// 实时视图（T-2c §4 D3）：把服务端 Batch 子帧与 Sync 累积成牌桌快照，是客户端唯一的 seq 权威
/// （<see cref="LastAppliedSeq"/>）。逐事件应用在 <see cref="EventViewCore"/> 内，本类负责 seq 规则、
/// Ack 出口与按视角旋转的投影。
/// seq 规则：整批落在已应用范围内（<c>seqBase + count − 1 ≤ LastAppliedSeq</c>）丢弃、不 Ack；
/// <b>前向跳号</b>（<c>seqBase &gt; LastAppliedSeq + 1</c>）不算失步——座位流对不可见事件整帧跳过、
/// 不占 seq，批基天然跳号（<c>SessionStream</c>）：照常应用、<see cref="LastAppliedSeq"/> 前进到
/// <c>seqBase + count − 1</c>、照常 Ack，只累计 <see cref="SkippedSeqGapCount"/> 供探针核对；
/// 首批（<see cref="LastAppliedSeq"/> 为 0）同规则。
/// <see cref="NeedsResync"/> 只表示真实故障（seq 计数回绕、无法继续推进）：置位期间禁用输入、状态行显示
/// 「同步中」、不 Ack，直到 <see cref="ApplyHistory"/> 补齐；背压溢出由连接层自行关闭，不在本类置位。
/// Ack 只在整批应用成功后发一次（<c>seqBase + count − 1</c>），<c>count = 0</c> 的空批不发 Ack。
/// 张数模型按 <c>0x03/0x04</c> 起算、<c>0x12</c> 加、<c>0x13</c> 减、<c>0x14</c> 按 <see cref="MeldKind"/> 扣、
/// <c>0x1C</c> 覆盖；<c>0x1B</c> 只写揭示，不动张数。
/// </summary>
public sealed class LiveView
{
    /// <summary>固定四座。</summary>
    private const int SeatCount = 4;

    /// <summary>同步中提示文案；真实故障未补齐期间顶替状态行。</summary>
    private const string ResyncStatusLine = "同步中";

    private static readonly CommandVerb[] NoActions = [];

    private readonly EventViewCore _core;
    private readonly Action<long> _sendAck;
    private readonly TenpaiHintBuilder? _tenpaiBuilder;
    private readonly ContentCatalog _content;

    /// <summary>最近一次 <see cref="Build"/> 的视角座位；请求与手牌都按它过滤。</summary>
    private byte _viewerSeat;

    private long _lastAppliedSeq;
    private long _lastBatchTick = -1;
    private int _needsResync;

    /// <summary>前向跳号的批数；自创建起累计、不随 <see cref="ApplyHistory"/> 重置，只作证据/探针口径。</summary>
    private long _skippedSeqGapCount;

    /// <summary>跳号批跳过的 seq 帧数（各批基差之和）；口径同 <see cref="_skippedSeqGapCount"/>。</summary>
    private long _skippedSeqFrameCount;

    /// <summary>创建实时视图。</summary>
    /// <param name="content">内容目录：牌面标签、鬼牌判定与手牌展示序都取它。</param>
    /// <param name="sendAck">
    /// Ack 出口：参数是本次应用后的 <c>lastAppliedSeq</c>。只有整批应用成功后调用一次，
    /// 空批与丢弃批不调用（跳号批照常调用）；本类不持有连接。
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> 或 <paramref name="sendAck"/> 为 null。</exception>
    public LiveView(ContentCatalog content, Action<long> sendAck, TenpaiHintBuilder? tenpaiBuilder = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(sendAck);

        _core = new EventViewCore(content);
        _sendAck = sendAck;
        _content = content;
        _tenpaiBuilder = tenpaiBuilder;
    }

    /// <summary>
    /// 真实故障（seq 计数回绕等无法继续推进的情形）未补齐：输入应禁用、状态行显示「同步中」、本端不 Ack，
    /// 等待 <see cref="ApplyHistory"/>。前向跳号是可见性过滤的结果，不置位（见 <see cref="ApplyBatch"/>）。
    /// </summary>
    public bool NeedsResync => Volatile.Read(ref _needsResync) != 0;

    /// <summary>最近一次应用的批所属 tick；未应用过为 -1。</summary>
    public long LastBatchTick => _lastBatchTick;

    /// <summary>最后应用的 seq；未应用过为 0。跳号批前进到 <c>seqBase + count − 1</c>，丢弃批不推进。</summary>
    public long LastAppliedSeq => _lastAppliedSeq;

    /// <summary>前向跳号的批数（只读计数）：可见性过滤导致的 seq 跳过，不打印、不进状态行。</summary>
    public long SkippedSeqGapCount => _skippedSeqGapCount;

    /// <summary>跳号批跳过的 seq 帧数（只读计数）：与 <see cref="SkippedSeqGapCount"/> 同口径。</summary>
    public long SkippedSeqFrameCount => _skippedSeqFrameCount;

    /// <summary>本座当前未关闭的请求（服务端已收窄的 <c>Allowed</c>）；观战或没有时为 null。</summary>
    public RequestOpenedPayload? OpenRequest => _viewerSeat < SeatCount ? _core.OpenRequestOf(_viewerSeat) : null;

    /// <summary>本座手牌展示序快照（与 <see cref="TableViewState.Hand"/> 同源）；观战为空。</summary>
    public IReadOnlyList<HandTileView> SelfHand =>
        _viewerSeat < SeatCount ? _core.SelfHandOf(_viewerSeat) : Array.Empty<HandTileView>();

    /// <summary>最近一局的结算载荷；未结算时为 null。</summary>
    public RoundEndedPayload? RoundResult => _core.RoundResult;

    /// <summary>整场结算载荷；未结束时为 null。</summary>
    public GameEndedPayload? GameResult => _core.GameResult;

    /// <summary>
    /// 应用一批子帧（T-2c §5 <c>Batch</c>）。seq 规则：整批已应用（<c>seqBase + count − 1 ≤ LastAppliedSeq</c>）
    /// 丢弃且不 Ack；部分重叠只应用未应用的后半段；首帧大于 <c>LastAppliedSeq + 1</c> 是前向跳号——
    /// 本流不可见事件整帧跳过、不占 seq 的必然结果，按正常批应用并 Ack，不置 <see cref="NeedsResync"/>。
    /// 应用成功后发一次 Ack（<c>seqBase + count − 1</c>）；<c>count = 0</c> 的空批更新 <see cref="LastBatchTick"/> 后返回。
    /// </summary>
    /// <param name="tick">批所属 tick。</param>
    /// <param name="seqBase">本批第一帧的 seq。</param>
    /// <param name="frames">子帧，顺序即线上顺序；payload 由调用方持有，本方法只在调用期间读取。</param>
    /// <returns>整批应用成功并已发 Ack 返回 true；重复/回退/空批/真实故障返回 false。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="frames"/> 为 null。</exception>
    public bool ApplyBatch(
        long tick,
        long seqBase,
        IReadOnlyList<(byte EventType, ReadOnlyMemory<byte> Payload)> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);

        int count = frames.Count;
        if (count == 0)
        {
            // 空批合法：只推进 tick，没有可应用事件，因此不发 Ack。
            _lastBatchTick = tick;
            return true;
        }

        if (NeedsResync)
        {
            // 真实故障未补齐：seq 已无法继续推进，应用只会放大错位。
            return false;
        }

        long lastSeq = seqBase + count - 1;
        if (lastSeq < seqBase)
        {
            // seq 计数回绕：批末端落到起点之前，无法继续推进。真实故障，等 ApplyHistory 从历史补齐。
            Volatile.Write(ref _needsResync, 1);
            return false;
        }

        if (lastSeq <= _lastAppliedSeq)
        {
            // 重复或回退：整批丢弃，不重复 Ack。
            return false;
        }

        if (seqBase > _lastAppliedSeq + 1)
        {
            // 前向跳号：本流不可见的事件整帧跳过、不占 seq（SessionStream），批基因此天然跳号。
            // 这是可见性过滤的结果而不是失步：照常应用、推进 seq、照常 Ack，只累计计数供探针核对。
            _skippedSeqGapCount++;
            _skippedSeqFrameCount += seqBase - _lastAppliedSeq - 1;
        }

        int offset = 0;
        long alreadyApplied = _lastAppliedSeq + 1 - seqBase;
        if (alreadyApplied > 0)
        {
            // 部分重叠：只应用尚未应用的后半段。
            offset = (int)alreadyApplied;
        }

        for (int index = offset; index < count; index++)
        {
            _core.Apply((StreamEventKind)frames[index].EventType, frames[index].Payload);
        }

        _lastAppliedSeq = lastSeq;
        _lastBatchTick = tick;
        _sendAck(lastSeq);
        return true;
    }

    /// <summary>
    /// 应用一帧 Sync。大厅态（kind 4）归大厅层，本层忽略；kind 0–3 只记日志、不消费（T-3 接管）。
    /// </summary>
    /// <param name="kind">Sync 帧的 kind 字节。</param>
    /// <param name="payload">kind 之后的载荷本体。</param>
    public void ApplySync(byte kind, ReadOnlyMemory<byte> payload)
    {
        if (kind == SyncKinds.Lobby)
        {
            return;
        }

        if (kind <= SyncKinds.TickCalibration)
        {
            GD.Print("LAN SYNC kind=" + kind.ToString() + " len=" + payload.Length.ToString() + " 未消费");
        }
    }

    /// <summary>
    /// 用历史帧补齐（T-3 重连调用）：清空累积后按顺序重放，末帧 seq 成为 <see cref="LastAppliedSeq"/>，
    /// 并清除 <see cref="NeedsResync"/>。本方法不发 Ack（历史不是新事件）。
    /// </summary>
    /// <param name="frames">按 seq 升序的历史帧；空列表等价于清空到初始状态。</param>
    /// <exception cref="ArgumentNullException"><paramref name="frames"/> 为 null。</exception>
    public void ApplyHistory(IReadOnlyList<StreamFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);

        _core.Reset();
        Volatile.Write(ref _needsResync, 0);
        _lastAppliedSeq = 0;
        _lastBatchTick = -1;

        for (int index = 0; index < frames.Count; index++)
        {
            _core.Apply(frames[index].Kind, frames[index].Payload);
        }

        if (frames.Count > 0)
        {
            StreamFrame last = frames[frames.Count - 1];
            _lastAppliedSeq = last.Seq;
            _lastBatchTick = last.Tick;
        }
    }

    /// <summary>
    /// 投影一帧：视角 0–3 按相对座位旋转（下标 = <c>(seat − viewerSeat + 4) % 4</c>），
    /// 自己手牌取展示序、按钮取本座请求的 <c>Allowed</c>；视角 255（观战，T-4 §3）不旋转、不索引 <c>Players[255]</c>、
    /// 无自己手牌与按钮（只读），身份盲观战的 <c>HandTiles</c> 恒空，全知观战由全景流自然填充。
    /// <see cref="NeedsResync"/> 期间无可用动作且状态行为「同步中」。
    /// </summary>
    /// <param name="viewerSeat">视角座位 0–3，或 255 表示观战。</param>
    /// <returns>本帧的只读牌桌快照。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="viewerSeat"/> 不在 0–3 且不等于 255。</exception>
    public TableViewState Build(
        byte viewerSeat,
        string? spectatorModeLabel = null,
        int countdownSeconds = -1,
        IReadOnlyList<ushort>? avatarIds = null,
        IReadOnlyList<string>? playerNames = null)
    {
        bool isSpectator = viewerSeat == byte.MaxValue;
        if (!isSpectator && viewerSeat >= SeatCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(viewerSeat),
                viewerSeat,
                "实时视图视角必须是 0–3 或 255（观战）。");
        }

        _viewerSeat = viewerSeat;
        var players = new PlayerView[SeatCount];
        for (byte seat = 0; seat < SeatCount; seat++)
        {
            int relativeSeat = isSpectator ? seat : (seat - viewerSeat + SeatCount) % SeatCount;
            byte seatState = _core.SeatStateOf(seat);
            ushort avatarId = avatarIds is not null && seat < avatarIds.Count
                ? avatarIds[seat]
                : (ushort)(seat + 1);
            string name = playerNames is not null && seat < playerNames.Count && !string.IsNullOrWhiteSpace(playerNames[seat])
                ? playerNames[seat]
                : (isSpectator ? $"{seat + 1}号位" : TableViewProjection.RelativeName(relativeSeat));
            players[relativeSeat] = new PlayerView(
                seat,
                (byte)relativeSeat,
                name,
                (short)_core.ScoreOf(seat),
                _core.BankerSeat == seat,
                _core.CurrentSeat == seat,
                _core.HandCountOf(seat),
                _core.MeldsOf(seat),
                _core.DiscardsOf(seat),
                _core.HandTilesOf(seat),
                _core.RevealedTilesOf(seat),
                (SeatState)seatState,
                seatState == (byte)SeatState.Online,
                avatarId,
                _core.MeldGroupsOf(seat),
                _core.LastDrawnTileIdOf(seat),
                _core.HasDrawnTileOf(seat));
        }

        return new TableViewState(
            _core.RoundNo,
            viewerSeat,
            _core.WallCount,
            players,
            isSpectator ? Array.Empty<HandTileView>() : SelfHand,
            null,
            isSpectator ? NoActions : EnabledActions(),
            NeedsResync ? ResyncStatusLine : _core.StatusLine,
            _core.HorseTiles(),
            _core.LastDiscardTileId,
            countdownSeconds,
            spectatorModeLabel,
            isSpectator ? null : BuildTenpai());
    }

    /// <summary>
    /// 联机路径的听牌提示：镜像视图里的己方手牌/副露与全部副露、弃牌；只对己方且局中生效。
    /// 暗杠组内 4 张的 <c>Type</c> 都是真牌种，按 Type 计数，不看 <c>IsBack</c>。
    /// </summary>
    private TenpaiHint? BuildTenpai()
    {
        if (_tenpaiBuilder is null || NeedsResync || RoundResult is not null || GameResult is not null)
        {
            return null;
        }

        IReadOnlyList<HandTileView> selfHand = SelfHand;
        var hand = new List<Tile>(selfHand.Count);
        int[] visible = new int[VisibleTileCounter.TileTypeCount];
        foreach (HandTileView tile in selfHand)
        {
            hand.Add(new Tile(tile.Id, tile.Type));
            VisibleTileCounter.Add(visible, tile.Type.Id);
        }

        var selfMelds = new List<Meld>();
        for (byte seat = 0; seat < SeatCount; seat++)
        {
            foreach (MeldGroupView group in _core.MeldGroupsOf(seat))
            {
                foreach (TileView tile in group.Tiles)
                {
                    VisibleTileCounter.Add(visible, tile.Type.Id);
                }

                if (seat != _viewerSeat)
                {
                    continue;
                }

                var tiles = new List<Tile>(group.Tiles.Count);
                foreach (TileView tile in group.Tiles)
                {
                    tiles.Add(new Tile(tile.Id, tile.Type));
                }

                try
                {
                    selfMelds.Add(new Meld(group.Kind, tiles, group.Kind != MeldKind.KongConcealed, Meld.NoTargetSeat));
                }
                catch (ArgumentException)
                {
                    return null;
                }
            }

            foreach (TileView tile in _core.DiscardsOf(seat))
            {
                VisibleTileCounter.Add(visible, tile.Type.Id);
            }
        }

        bool discardTurn = OpenRequest is { } request
            && TableViewProjection.IsAllowed(request.Allowed, CommandVerb.Discard);
        return _tenpaiBuilder.Build(hand, selfMelds, visible, _content.Joker.Type ?? default, discardTurn, inRound: true);
    }

    /// <summary>本帧可用动作：取本座请求的 <c>Allowed</c> 位集（服务端已收窄）；同步中无动作。</summary>
    /// <returns>按固定顺序排列的动词列表。</returns>
    private IReadOnlyList<CommandVerb> EnabledActions()
    {
        if (NeedsResync || _core.OpenRequestOf(_viewerSeat) is not { } request)
        {
            return NoActions;
        }

        return TableViewProjection.MapAllowedActions(request.Allowed);
    }
}
