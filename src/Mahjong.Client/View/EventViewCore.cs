using System.Text;
using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Stream;

namespace Mahjong.Client.View;

/// <summary>
/// 事件应用内核（T-2c §4 D3）：把流层事件逐条累积成视图状态，供 <see cref="ReplayView"/> 与 <see cref="LiveView"/>
/// 共用，两者只在投影（各自 <c>Build</c>）上分叉。只读事件载荷，不跑 Flow、不建规则状态、不持有会话；
/// 载荷按语义范围校验：座号必须 0–3、物理牌 id 必须 1–136；结构合法但语义非法的帧只跳过、不抛异常；
/// 载荷读取失败按损坏处理：跳过该事件并计入 <see cref="SkippedFrameCount"/>，读取与校验都在状态变更之前完成。
/// 张数模型是独立的一张表：<c>Deal/HandSync</c> 起算、<c>Drew</c> 加、<c>Discarded</c> 减、<c>Meld</c> 按
/// <see cref="MeldKind"/> 扣、<c>HandCount</c> 覆盖；<c>Reveal</c> 只写揭示，不动张数。
/// </summary>
internal sealed class EventViewCore
{
    /// <summary>固定四座。</summary>
    private const int SeatCount = 4;

    /// <summary>最小物理牌 id：牌种 0 的首张。</summary>
    private const int MinTileId = 1;

    /// <summary>最大物理牌 id：牌种 33 的最后一张（1–136 由 typeId*4+copy+1 生成，牌种 0–33）。</summary>
    private const int MaxTileId = 136;

    /// <summary>尚无行动座位的哨兵：任何真实座号都不等于该值，无帧时不误标行动者。</summary>
    private const byte NoCurrentSeat = byte.MaxValue;

    private readonly ContentCatalog _content;
    private readonly List<ushort>[] _hands = new List<ushort>[SeatCount];
    private readonly List<MeldView>[] _melds = new List<MeldView>[SeatCount];
    private readonly List<ushort>[] _discards = new List<ushort>[SeatCount];

    /// <summary>揭示表：由 <c>0x1B Reveal</c> 写入，只有投影层决定是否展示。</summary>
    private readonly List<ushort>[] _revealed = new List<ushort>[SeatCount];

    /// <summary>马牌表：只累积、不参与本仓渲染（公共区展示归 T-4/T-5）。</summary>
    private readonly List<HorseView> _horses = [];

    private readonly int[] _scores = new int[SeatCount];

    /// <summary>座位状态表：按 <c>0x19 SeatStateChanged</c> 累积。</summary>
    private readonly byte[] _seatStates = new byte[SeatCount];

    /// <summary>张数表：张数模型唯一来源，与手牌牌面解耦。</summary>
    private readonly byte[] _handCounts = new byte[SeatCount];

    /// <summary>各座当前未关闭的请求；按 <c>0x15</c> 写、<c>0x16</c> 按请求号清。</summary>
    private readonly RequestOpenedPayload?[] _openRequests = new RequestOpenedPayload?[SeatCount];

    private byte _roundNo;
    private byte _bankerSeat;
    private ushort _wallCount;
    private ushort? _lastDiscardTileId;
    private readonly ushort?[] _lastDrawnTileId = new ushort?[SeatCount];
    private readonly bool[] _hasDrawnTile = new bool[SeatCount];

    /// <summary>当前行动座位；从未收到 RoundStarted/TurnStarted 时为 <see cref="NoCurrentSeat"/>。</summary>
    private byte _currentSeat = NoCurrentSeat;

    private string _statusLine = string.Empty;

    /// <summary>创建内核。</summary>
    /// <param name="content">内容目录：牌面标签、鬼牌判定与手牌展示序都取它。</param>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> 为 null。</exception>
    public EventViewCore(ContentCatalog content)
    {
        ArgumentNullException.ThrowIfNull(content);

        _content = content;
        for (int seat = 0; seat < SeatCount; seat++)
        {
            _hands[seat] = [];
            _melds[seat] = [];
            _discards[seat] = [];
            _revealed[seat] = [];
        }
    }
    /// <summary>被按损坏跳过的事件数；宿主可据此提示数据异常。</summary>
    public int SkippedFrameCount { get; private set; }

    /// <summary>状态行文案：局/行动/打牌提示，由事件推进，可由宿主覆盖（拖动预览等）。</summary>
    public string StatusLine => _statusLine;

    /// <summary>当前局号 1–8；未收到 RoundStarted 时为 0。</summary>
    public byte RoundNo => _roundNo;

    /// <summary>本局庄家座位；未收到 RoundStarted 时为 0。</summary>
    public byte BankerSeat => _bankerSeat;

    /// <summary>牌墙余牌；由 RoundStarted/Drew 推进。</summary>
    public ushort WallCount => _wallCount;

    /// <summary>当前行动座位；无帧时为 255。</summary>
    public byte CurrentSeat => _currentSeat;

    /// <summary>最近一局的结算载荷；未结算时为 null。</summary>
    public RoundEndedPayload? RoundResult { get; private set; }

    /// <summary>整场结算载荷；未结束时为 null。</summary>
    public GameEndedPayload? GameResult { get; private set; }

    /// <summary>已累积的马牌项数；马牌内容只入数据模型。</summary>
    public int HorseCount => _horses.Count;

    /// <summary>最近打出的仍在牌河中的牌 id；已被鸣走或新开局时为 null。</summary>
    public ushort? LastDiscardTileId => _lastDiscardTileId;

    /// <summary>清空全部累积状态。</summary>
    public void Reset()
    {
        SkippedFrameCount = 0;
        for (int seat = 0; seat < SeatCount; seat++)
        {
            _hands[seat].Clear();
            _melds[seat].Clear();
            _discards[seat].Clear();
            _revealed[seat].Clear();
            _scores[seat] = 0;
            _seatStates[seat] = 0;
            _handCounts[seat] = 0;
            _openRequests[seat] = null;
            _lastDrawnTileId[seat] = null;
            _hasDrawnTile[seat] = false;
        }

        _horses.Clear();
        _roundNo = 0;
        _bankerSeat = 0;
        _wallCount = 0;
        _lastDiscardTileId = null;
        _currentSeat = NoCurrentSeat;
        _statusLine = string.Empty;
        RoundResult = null;
        GameResult = null;
    }

    /// <summary>只改状态行文案，不动累积状态；下一次事件转移会覆盖它。</summary>
    /// <param name="statusLine">状态行文案。</param>
    /// <exception cref="ArgumentNullException"><paramref name="statusLine"/> 为 null。</exception>
    public void SetStatusLine(string statusLine)
    {
        ArgumentNullException.ThrowIfNull(statusLine);

        _statusLine = statusLine;
    }

    /// <summary>
    /// 应用一条事件。<paramref name="payload"/> 是该种类的载荷本体（不含类型字节）。异常边界在本方法内：
    /// 载荷损坏只计入 <see cref="SkippedFrameCount"/>，不抛给宿主。
    /// </summary>
    /// <param name="kind">流层事件种类。</param>
    /// <param name="payload">事件载荷。</param>
    public void Apply(StreamEventKind kind, ReadOnlyMemory<byte> payload)
    {
        try
        {
            ApplyEvent(kind, payload);
        }
        catch (Exception exception) when (IsCorruptPayload(exception))
        {
            SkippedFrameCount++;
        }
    }

    /// <summary>该座手牌物理牌 id 累积（本座才有真牌面；他家为空，张数走 <see cref="HandCountOf"/>）。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>手牌序列（活引用）。</returns>
    public IReadOnlyList<ushort> HandOf(byte seat) => _hands[seat];

    /// <summary>该座手牌张数（张数模型）。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>张数。</returns>
    public int HandCountOf(byte seat) => _handCounts[seat];

    /// <summary>该座累计分数。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>分数。</returns>
    public int ScoreOf(byte seat) => _scores[seat];

    /// <summary>该座座位状态编码（0 在线 / 1 宽限 / 2 托管 / 3 离线）。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>状态编码。</returns>
    public byte SeatStateOf(byte seat) => _seatStates[seat];

    /// <summary>该座当前未关闭的请求；没有或座号越界（如观战 255）时为 null。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>请求载荷或 null。</returns>
    public RequestOpenedPayload? OpenRequestOf(byte seat) => seat < SeatCount ? _openRequests[seat] : null;

    /// <summary>该座最近摸入且尚未打出的物理牌 id；未摸牌或已出牌/鸣牌时为 null。</summary>
    public ushort? LastDrawnTileIdOf(byte seat) => seat < SeatCount ? _lastDrawnTileId[seat] : null;

    /// <summary>该座当前是否处于「刚摸牌未出牌/鸣牌」阶段（暗牌对手也可用此显示摸牌间距）。</summary>
    public bool HasDrawnTileOf(byte seat) => seat < SeatCount && _hasDrawnTile[seat];

    /// <summary>该座副露：一项一个副露，文本是种类缩写加每张牌标签。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>副露快照；无副露返回空集合。</returns>
    public IReadOnlyList<TileView> MeldsOf(byte seat)
    {
        List<MeldView> melds = _melds[seat];
        if (melds.Count == 0)
        {
            return Array.Empty<TileView>();
        }

        var views = new TileView[melds.Count];
        for (int index = 0; index < melds.Count; index++)
        {
            MeldView meld = melds[index];
            var text = new StringBuilder(TableViewProjection.MeldAbbreviation(meld.Kind));
            for (int tileIndex = 0; tileIndex < meld.TileIds.Count; tileIndex++)
            {
                text.Append(' ').Append(TableViewProjection.LabelOfCardId(_content, meld.TileIds[tileIndex]));
            }

            views[index] = new TileView(meld.TileIds[0], text.ToString(), false, TypeOf(meld.TileIds[0]));
        }

        return views;
    }

    /// <summary>该座副露分组：暗杠第 2、3 张标记牌背，第 1、4 张及明牌副露正面倒牌。</summary>
    public IReadOnlyList<MeldGroupView> MeldGroupsOf(byte seat)
    {
        List<MeldView> melds = _melds[seat];
        if (melds.Count == 0)
        {
            return Array.Empty<MeldGroupView>();
        }

        var groups = new MeldGroupView[melds.Count];
        for (int index = 0; index < melds.Count; index++)
        {
            MeldView meld = melds[index];
            var tiles = new TileView[meld.TileIds.Count];
            for (int tileIndex = 0; tileIndex < meld.TileIds.Count; tileIndex++)
            {
                ushort tileId = meld.TileIds[tileIndex];
                bool isBack = meld.Kind == MeldKind.KongConcealed && tileIndex is 1 or 2;
                tiles[tileIndex] = new TileView(
                    tileId,
                    TableViewProjection.LabelOfCardId(_content, tileId),
                    IsJoker(tileId),
                    TypeOf(tileId),
                    IsBack: isBack);
            }

            groups[index] = new MeldGroupView(meld.Kind, tiles);
        }

        return groups;
    }

    /// <summary>本局翻出的马牌列表；命中赢家座位的马牌标记 <c>IsWinning</c>。</summary>
    public IReadOnlyList<TileView> HorseTiles()
    {
        if (_horses.Count == 0)
        {
            return Array.Empty<TileView>();
        }

        var tiles = new TileView[_horses.Count];
        for (int index = 0; index < _horses.Count; index++)
        {
            HorseView horse = _horses[index];
            bool isWinning = RoundResult is { WinnerSeat: >= 0 } result && horse.Seat == result.WinnerSeat;
            tiles[index] = new TileView(
                horse.TileId,
                TableViewProjection.LabelOfCardId(_content, horse.TileId),
                IsJoker(horse.TileId),
                TypeOf(horse.TileId),
                IsWinning: isWinning);
        }

        return tiles;
    }

    /// <summary>该座弃牌区，下标即稠密槽位。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>弃牌快照；无弃牌返回空集合。</returns>
    public IReadOnlyList<TileView> DiscardsOf(byte seat)
    {
        List<ushort> discards = _discards[seat];
        if (discards.Count == 0)
        {
            return Array.Empty<TileView>();
        }

        var views = new TileView[discards.Count];
        for (int index = 0; index < discards.Count; index++)
        {
            ushort tileId = discards[index];
            views[index] = new TileView(tileId, TableViewProjection.LabelOfCardId(_content, tileId), IsJoker(tileId), TypeOf(tileId));
        }

        return views;
    }
    /// <summary>该座手牌真牌面，按 <see cref="HandOrdering"/> 排序，最近摸入的牌放末尾。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>牌面快照；空手牌返回空集合。</returns>
    public IReadOnlyList<TileView> HandTilesOf(byte seat)
    {
        List<ushort> hand = _hands[seat];
        if (hand.Count == 0)
        {
            return Array.Empty<TileView>();
        }

        IReadOnlyList<Tile> ordered = OrderHandForDisplay(hand, _lastDrawnTileId[seat]);
        var views = new TileView[ordered.Count];
        for (int index = 0; index < ordered.Count; index++)
        {
            Tile tile = ordered[index];
            views[index] = new TileView(
                tile.Id,
                TableViewProjection.LabelOfCardId(_content, tile.Id),
                IsJoker(tile.Id),
                tile.Type);
        }

        return views;
    }

    /// <summary>该座已揭示的手牌（<c>0x1B Reveal</c> 写入），顺序同载荷；赢家末张标记胡牌。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>揭示快照；未揭示返回空集合。</returns>
    public IReadOnlyList<TileView> RevealedTilesOf(byte seat)
    {
        List<ushort> revealed = _revealed[seat];
        if (revealed.Count == 0)
        {
            return Array.Empty<TileView>();
        }

        bool isWinner = RoundResult is { WinnerSeat: >= 0 } result && result.WinnerSeat == seat;
        var views = new TileView[revealed.Count];
        for (int index = 0; index < revealed.Count; index++)
        {
            ushort tileId = revealed[index];
            bool isWinningTile = isWinner && index == revealed.Count - 1;
            views[index] = new TileView(
                tileId,
                TableViewProjection.LabelOfCardId(_content, tileId),
                IsJoker(tileId),
                TypeOf(tileId),
                IsWinning: isWinningTile);
        }

        return views;
    }

    /// <summary>该座手牌的展示序快照：按 <see cref="HandOrdering"/> 排序（刚摸到的牌排末尾），槽位回填累积下标。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>展示序手牌；空手牌返回空集合。</returns>
    public IReadOnlyList<HandTileView> SelfHandOf(byte seat)
    {
        List<ushort> accumulated = _hands[seat];
        if (accumulated.Count == 0)
        {
            return Array.Empty<HandTileView>();
        }

        IReadOnlyList<Tile> ordered = OrderHandForDisplay(accumulated, _lastDrawnTileId[seat]);
        var hand = new HandTileView[ordered.Count];
        for (int index = 0; index < ordered.Count; index++)
        {
            Tile tile = ordered[index];
            hand[index] = new HandTileView(
                tile.Id,
                TableViewProjection.LabelOfCardId(_content, tile.Id),
                IsJoker(tile.Id),
                IndexOfId(accumulated, tile.Id),
                tile.Type);
        }

        return hand;
    }

    private IReadOnlyList<Tile> OrderHandForDisplay(List<ushort> accumulated, ushort? lastDrawnTileId)
    {
        var tiles = new Tile[accumulated.Count];
        for (int index = 0; index < tiles.Length; index++)
        {
            tiles[index] = TileOf(accumulated[index]);
        }

        return TableViewProjection.OrderForTableDisplay(tiles, _content.Joker, lastDrawnTileId);
    }

    /// <summary>把流层种类换算到会话域再读载荷：两域数值不同，客户端不引用 internal 的映射表。</summary>
    /// <param name="kind">流层事件种类。</param>
    /// <returns>同语义的会话事件种类。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> 不是可累积的事件种类。</exception>
    private static SessionEventKind ToSessionKind(StreamEventKind kind) => kind switch
    {
        StreamEventKind.Deal => SessionEventKind.Deal,
        StreamEventKind.HandSync => SessionEventKind.HandSync,
        StreamEventKind.RoundStarted => SessionEventKind.RoundStarted,
        StreamEventKind.TurnStarted => SessionEventKind.TurnStarted,
        StreamEventKind.Drew => SessionEventKind.Drew,
        StreamEventKind.Discarded => SessionEventKind.Discarded,
        StreamEventKind.Meld => SessionEventKind.Meld,
        StreamEventKind.RequestOpened => SessionEventKind.RequestOpened,
        StreamEventKind.RequestClosed => SessionEventKind.RequestClosed,
        StreamEventKind.RoundEnded => SessionEventKind.RoundEnded,
        StreamEventKind.GameEnded => SessionEventKind.GameEnded,
        StreamEventKind.SeatStateChanged => SessionEventKind.SeatStateChanged,
        StreamEventKind.HorseRevealed => SessionEventKind.HorseRevealed,
        StreamEventKind.Reveal => SessionEventKind.Reveal,
        StreamEventKind.HandCount => SessionEventKind.HandCount,
        _ => throw new ArgumentOutOfRangeException(
            nameof(kind),
            kind,
            "事件种类必须是已定义的 StreamEventKind。"),
    };
    /// <summary>按事件逐行转移累积状态；14 类事件对应 T-2c §5 转移表。</summary>
    /// <param name="kind">流层事件种类。</param>
    /// <param name="payload">事件载荷。</param>
    private void ApplyEvent(StreamEventKind kind, ReadOnlyMemory<byte> payload)
    {
        SessionEventKind sessionKind;
        try
        {
            sessionKind = ToSessionKind(kind);
        }
        catch (ArgumentOutOfRangeException)
        {
            // 封包标记或未定义种类没有可累积内容：按跳过处理，不计损坏。
            return;
        }

        // seq/tick 只是读取器的必填载体：载荷读取只依赖种类与 payload。
        var sessionEvent = new SessionEvent(0, 0, sessionKind, payload);
        switch (sessionKind)
        {
            case SessionEventKind.RoundStarted:
            {
                RoundStartedPayload started = SessionEventPayloadReader.ReadRoundStarted(sessionEvent);
                if (!IsValidSeat(started.BankerSeat))
                {
                    // 语义非法的庄家座：整条跳过，不清局、不改局号/余牌/行动座位。
                    break;
                }

                ClearRound();

                // 新局收起上一局结算层：宿主按 RoundResult 是否为空决定显隐，不清就会用新局号显示旧局分数。
                RoundResult = null;
                _roundNo = started.RoundNo;
                _bankerSeat = started.BankerSeat;
                _wallCount = started.WallCount;
                _currentSeat = started.BankerSeat;
                _statusLine = "第 " + started.RoundNo + "/8 局 庄" + (started.BankerSeat + 1);
                break;
            }

            case SessionEventKind.TurnStarted:
            {
                TurnStartedPayload turn = SessionEventPayloadReader.ReadTurnStarted(sessionEvent);
                if (!IsValidSeat(turn.Seat))
                {
                    // 语义非法的行动座：整条跳过，不改行动座位与状态行。
                    break;
                }

                _currentSeat = turn.Seat;
                _statusLine = "行动：" + PlayerName(turn.Seat);
                break;
            }

            case SessionEventKind.Deal:
            {
                DealPayload dealt = SessionEventPayloadReader.ReadDeal(sessionEvent);
                SetHand(dealt.Seat, dealt.TileIds);
                SetHandCount(dealt.Seat, dealt.TileIds.Length > 0 ? dealt.TileIds.Length : dealt.Count);
                if (IsValidSeat(dealt.Seat))
                {
                    _lastDrawnTileId[dealt.Seat] = null;
                    _hasDrawnTile[dealt.Seat] = false;
                }

                break;
            }

            case SessionEventKind.HandSync:
            {
                HandSyncPayload synced = SessionEventPayloadReader.ReadHandSync(sessionEvent);
                SetHand(synced.Seat, synced.TileIds);
                SetHandCount(synced.Seat, synced.TileIds.Length > 0 ? synced.TileIds.Length : synced.Count);
                if (IsValidSeat(synced.Seat))
                {
                    _lastDrawnTileId[synced.Seat] = null;
                    _hasDrawnTile[synced.Seat] = false;
                }

                break;
            }

            case SessionEventKind.Drew:
            {
                DrewPayload drew = SessionEventPayloadReader.ReadDrew(sessionEvent);
                if (!IsValidSeat(drew.Seat))
                {
                    // 语义非法的座号：整条跳过，余牌与状态行都不动。
                    break;
                }

                if (IsValidTileId(drew.TileId))
                {
                    _hands[drew.Seat].Add((ushort)drew.TileId);
                    _lastDrawnTileId[drew.Seat] = (ushort)drew.TileId;
                }
                else
                {
                    _lastDrawnTileId[drew.Seat] = null;
                }

                _hasDrawnTile[drew.Seat] = true;
                AddHandCount(drew.Seat, 1);
                _wallCount = drew.WallCount;
                _statusLine = "摸牌";
                break;
            }

            case SessionEventKind.Discarded:
            {
                DiscardedPayload discarded = SessionEventPayloadReader.ReadDiscarded(sessionEvent);
                if (!IsValidSeat(discarded.Seat) || !IsValidTileId(discarded.TileId))
                {
                    // 语义非法：整条跳过——不撤手牌、不落位、不改状态行（状态行需要合法牌面标签）。
                    break;
                }

                RemoveFirst(_hands[discarded.Seat], discarded.TileId);
                _lastDrawnTileId[discarded.Seat] = null;
                _hasDrawnTile[discarded.Seat] = false;

                // slot 是该座弃牌列表的稠密下标：列表被鸣牌压缩后长度已变，落位按当前长度重算。
                List<ushort> discards = _discards[discarded.Seat];
                int slot = discarded.Slot > discards.Count ? discards.Count : discarded.Slot;
                discards.Insert(slot, discarded.TileId);
                _lastDiscardTileId = discarded.TileId;
                AddHandCount(discarded.Seat, -1);
                _statusLine = "打 " + TableViewProjection.LabelOfCardId(_content, discarded.TileId);
                break;
            }

            case SessionEventKind.Meld:
            {
                MeldPayload meld = SessionEventPayloadReader.ReadMeld(sessionEvent);
                ApplyMeld(meld);
                break;
            }

            case SessionEventKind.RequestOpened:
            {
                RequestOpenedPayload opened = SessionEventPayloadReader.ReadRequestOpened(sessionEvent);
                if (!IsValidSeat(opened.Seat))
                {
                    break;
                }

                _openRequests[opened.Seat] = opened;
                break;
            }

            case SessionEventKind.RequestClosed:
            {
                RequestClosedPayload closed = SessionEventPayloadReader.ReadRequestClosed(sessionEvent);
                for (int seat = 0; seat < SeatCount; seat++)
                {
                    if (_openRequests[seat] is { } open && open.RequestId == closed.RequestId)
                    {
                        _openRequests[seat] = null;
                    }
                }

                break;
            }

            case SessionEventKind.RoundEnded:
            {
                RoundEndedPayload ended = SessionEventPayloadReader.ReadRoundEnded(sessionEvent);
                for (int seat = 0; seat < SeatCount; seat++)
                {
                    _scores[seat] += ended.ScoreDelta[seat];
                }

                RoundResult = ended;
                break;
            }

            case SessionEventKind.GameEnded:
            {
                GameEndedPayload ended = SessionEventPayloadReader.ReadGameEnded(sessionEvent);
                for (int seat = 0; seat < SeatCount; seat++)
                {
                    _scores[seat] = ended.TotalScores[seat];
                }

                GameResult = ended;
                break;
            }

            case SessionEventKind.SeatStateChanged:
            {
                SeatStateChangedPayload changed = SessionEventPayloadReader.ReadSeatStateChanged(sessionEvent);
                if (!IsValidSeat(changed.Seat))
                {
                    // 语义非法的座号：整条跳过，不写座位状态表。
                    break;
                }

                _seatStates[changed.Seat] = changed.State;
                break;
            }

            case SessionEventKind.HorseRevealed:
            {
                HorseRevealedPayload horse = SessionEventPayloadReader.ReadHorseRevealed(sessionEvent);
                if (!IsValidSeat(horse.HorseSeat) || !IsValidTileId(horse.TileId))
                {
                    // 语义非法的马牌：整条跳过，不入马牌表。
                    break;
                }

                _horses.Add(new HorseView(horse.HorseSeat, horse.TileId));
                break;
            }

            case SessionEventKind.Reveal:
            {
                RevealPayload reveal = SessionEventPayloadReader.ReadReveal(sessionEvent);
                if (!IsValidSeat(reveal.Seat) || !AreAllTileIdsValid(reveal.TileIds))
                {
                    // 语义非法的揭示：整条跳过，不改已揭示表。
                    break;
                }

                List<ushort> revealed = _revealed[reveal.Seat];
                revealed.Clear();
                for (int index = 0; index < reveal.TileIds.Length; index++)
                {
                    revealed.Add(reveal.TileIds[index]);
                }

                break;
            }

            case SessionEventKind.HandCount:
            {
                HandCountPayload counted = SessionEventPayloadReader.ReadHandCount(sessionEvent);
                if (!IsValidSeat(counted.Seat))
                {
                    break;
                }

                _handCounts[counted.Seat] = counted.Count;
                break;
            }

            default:
                break;
        }
    }
    /// <summary>
    /// 副露转移：先移走手牌中本座持有的牌（补杠只有第 4 张在手里），被鸣张从目标座弃牌区移除
    /// （其后下标左移即压缩）；补杠按牌种把既有碰原地升级，其余三种追加一项。
    /// 座号或目标座越界、牌 id 不在 1–136、牌 id 为空时整条跳过，先校验后变更，不做部分应用。
    /// 补杠没有同牌种的既有碰时同样整条跳过：不追加伪副露，手牌/弃牌/张数/状态行也不动。
    /// 张数按 <see cref="MeldKind"/> 扣：碰 −2、明杠 −3、暗杠 −4、补杠 −1。
    /// </summary>
    /// <param name="payload">副露载荷。</param>
    private void ApplyMeld(MeldPayload payload)
    {
        ushort[] tileIds = payload.TileIds;
        if (!IsValidSeat(payload.Seat)
            || (payload.TargetSeat != Meld.NoTargetSeat && !IsValidSeat(payload.TargetSeat))
            || !AreAllTileIdsValid(tileIds))
        {
            // 语义非法：整条跳过，手牌/弃牌/副露都不动（避免半状态）。
            return;
        }

        if (tileIds.Length == 0)
        {
            // 结构校验允许 count = 0 的头；空副露没有可显示内容，不改变累积。
            return;
        }

        MeldView? supplementTarget = null;
        if (payload.Kind == MeldKind.KongSupplement)
        {
            supplementTarget = FindPong(payload.Seat, tileIds[0]);
            if (supplementTarget is null)
            {
                return;
            }
        }

        List<ushort> hand = _hands[payload.Seat];
        var takenFromHand = new List<ushort>(tileIds.Length);
        for (int index = 0; index < tileIds.Length; index++)
        {
            if (RemoveFirst(hand, tileIds[index]))
            {
                takenFromHand.Add(tileIds[index]);
            }
        }

        if (supplementTarget is not null)
        {
            ushort supplement = takenFromHand.Count > 0 ? takenFromHand[^1] : tileIds[^1];
            supplementTarget.TileIds.Add(supplement);
            supplementTarget.Kind = MeldKind.KongSupplement;
            supplementTarget.TargetSeat = Meld.NoTargetSeat;
            AddHandCount(payload.Seat, -MeldDeduction(MeldKind.KongSupplement));
            _lastDrawnTileId[payload.Seat] = null;
            _hasDrawnTile[payload.Seat] = false;
            _statusLine = TableViewProjection.MeldAbbreviation(payload.Kind);
            return;
        }

        if (payload.TargetSeat != Meld.NoTargetSeat)
        {
            RemoveClaimedDiscard(payload.TargetSeat, tileIds);
        }

        _melds[payload.Seat].Add(new MeldView(payload.Kind, payload.TargetSeat, tileIds));
        AddHandCount(payload.Seat, -MeldDeduction(payload.Kind));
        _lastDrawnTileId[payload.Seat] = null;
        _hasDrawnTile[payload.Seat] = false;
        _statusLine = TableViewProjection.MeldAbbreviation(payload.Kind);
    }

    /// <summary>副露从手牌扣掉的张数（T-2c §4 D3 张数表）。</summary>
    /// <param name="kind">副露种类。</param>
    /// <returns>应扣张数。</returns>
    private static int MeldDeduction(MeldKind kind) => kind switch
    {
        MeldKind.Pong => 2,
        MeldKind.KongExposed => 3,
        MeldKind.KongConcealed => 4,
        _ => 1,
    };

    /// <summary>按牌种找该座既有的碰；补杠只升级这种项，不新增项。</summary>
    /// <param name="seat">副露座位。</param>
    /// <param name="sampleTileId">副露内任一牌 id，只用来取牌种。</param>
    /// <returns>同牌种的碰；没有返回 null。</returns>
    private MeldView? FindPong(byte seat, ushort sampleTileId)
    {
        ushort typeId = ToTypeId(sampleTileId);
        foreach (MeldView meld in _melds[seat])
        {
            if (meld.Kind == MeldKind.Pong
                && meld.TileIds.Count > 0
                && ToTypeId(meld.TileIds[0]) == typeId)
            {
                return meld;
            }
        }

        return null;
    }

    /// <summary>把被鸣的牌从目标座弃牌区移除；移除后其后元素下标左移即压缩，其余座位弃牌不动。</summary>
    /// <param name="seat">被取牌的座位。</param>
    /// <param name="tileIds">副露的全部牌 id，其中至多一张来自该座弃牌区。</param>
    private void RemoveClaimedDiscard(byte seat, ushort[] tileIds)
    {
        List<ushort> discards = _discards[seat];
        for (int index = 0; index < tileIds.Length; index++)
        {
            if (RemoveFirst(discards, tileIds[index]))
            {
                if (_lastDiscardTileId == tileIds[index])
                {
                    _lastDiscardTileId = null;
                }

                return;
            }
        }
    }

    /// <summary>用 Deal/HandSync 的牌 id 全量替换该座手牌：座号越界整条忽略，非法牌 id 逐项跳过。</summary>
    /// <param name="seat">座位；不在 0–3 时不改任何手牌。</param>
    /// <param name="tileIds">该座手牌真值；不在 1–136 的项丢弃，其余按原顺序保留。</param>
    private void SetHand(byte seat, ushort[] tileIds)
    {
        if (!IsValidSeat(seat))
        {
            return;
        }

        List<ushort> hand = _hands[seat];
        hand.Clear();
        for (int index = 0; index < tileIds.Length; index++)
        {
            if (IsValidTileId(tileIds[index]))
            {
                hand.Add(tileIds[index]);
            }
        }
    }

    /// <summary>把该座张数写成实测值（Deal/HandSync 起算）；越界座号忽略。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="count">张数，负数截到 0。</param>
    private void SetHandCount(byte seat, int count)
    {
        if (!IsValidSeat(seat))
        {
            return;
        }

        _handCounts[seat] = ClampCount(count);
    }

    /// <summary>在该座张数上加减；越界座号忽略，结果截到 0–255。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="delta">增量，可为负。</param>
    private void AddHandCount(byte seat, int delta)
    {
        if (!IsValidSeat(seat))
        {
            return;
        }

        _handCounts[seat] = ClampCount(_handCounts[seat] + delta);
    }

    /// <summary>张数落到字节域：负数按 0、超过 255 按 255。</summary>
    /// <param name="count">原值。</param>
    /// <returns>字节域张数。</returns>
    private static byte ClampCount(int count) =>
        (byte)(count < 0 ? 0 : count > byte.MaxValue ? byte.MaxValue : count);

    /// <summary>一局开始只清空牌面累积（手牌/副露/弃牌/揭示/马牌/张数/未关请求），总分与座位状态跨局保留。</summary>
    private void ClearRound()
    {
        for (int seat = 0; seat < SeatCount; seat++)
        {
            _hands[seat].Clear();
            _melds[seat].Clear();
            _discards[seat].Clear();
            _revealed[seat].Clear();
            _handCounts[seat] = 0;
            _openRequests[seat] = null;
            _lastDrawnTileId[seat] = null;
            _hasDrawnTile[seat] = false;
        }

        _horses.Clear();
        _lastDiscardTileId = null;
    }

    /// <summary>显示名按 D-M1-12：座位 s 的玩家名是 <c>玩家{s+1}</c>。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>玩家名。</returns>
    private static string PlayerName(byte seat) => "玩家" + (seat + 1);

    /// <summary>座号是否在固定四座内；越界的事件整条跳过，不索引四座数组。</summary>
    /// <param name="seat">座号。</param>
    /// <returns>0–3 返回 true。</returns>
    private static bool IsValidSeat(byte seat) => seat < SeatCount;

    /// <summary>物理牌 id 是否在 1–136；越界牌反推牌种会抛异常。</summary>
    /// <param name="tileId">物理牌 id。</param>
    /// <returns>1–136 返回 true。</returns>
    private static bool IsValidTileId(int tileId) => tileId >= MinTileId && tileId <= MaxTileId;

    /// <summary>
    /// 异常是否属于「载荷损坏」这一类可跳过的情况；<see cref="ArgumentException"/> 覆盖
    /// <see cref="ArgumentOutOfRangeException"/>。其余异常不在此列，照常上抛。
    /// </summary>
    /// <param name="exception">读取载荷或状态转移中抛出的异常。</param>
    /// <returns>载荷损坏返回 true。</returns>
    private static bool IsCorruptPayload(Exception exception) =>
        exception is InvalidDataException
            or ArgumentException
            or IndexOutOfRangeException
            or OverflowException;

    /// <summary>牌 id 序列是否全部在 1–136；空序列视为全部合法（空副露另按跳过处理）。</summary>
    /// <param name="tileIds">牌 id 序列。</param>
    /// <returns>全部合法返回 true。</returns>
    private static bool AreAllTileIdsValid(ushort[] tileIds)
    {
        for (int index = 0; index < tileIds.Length; index++)
        {
            if (!IsValidTileId(tileIds[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>物理牌 id 到牌种 id：1–136 由 <c>typeId * 4 + copy + 1</c> 生成。</summary>
    /// <param name="tileId">物理牌 id。</param>
    /// <returns>牌种 id。</returns>
    private static ushort ToTypeId(ushort tileId) => (ushort)((tileId - 1) / 4);

    /// <summary>物理牌 id 到逻辑牌种。</summary>
    private TileType TypeOf(ushort tileId) => _content.GetTileType(ToTypeId(tileId));

    /// <summary>物理牌 id 到带牌种的牌对象。</summary>
    /// <param name="tileId">物理牌 id。</param>
    /// <returns>牌对象。</returns>
    private Tile TileOf(ushort tileId) => new(tileId, TypeOf(tileId));

    /// <summary>是否当前内容目录的鬼牌牌种。</summary>
    /// <param name="tileId">物理牌 id。</param>
    /// <returns>是鬼牌返回 true。</returns>
    private bool IsJoker(ushort tileId) =>
        _content.Joker.Type is { } jokerType && ToTypeId(tileId) == jokerType.Id;

    /// <summary>首张匹配的物理牌 id 在序列中的下标；不存在返回 -1。</summary>
    /// <param name="ids">牌 id 序列。</param>
    /// <param name="tileId">要找的牌。</param>
    /// <returns>下标或 -1。</returns>
    private static int IndexOfId(IReadOnlyList<ushort> ids, ushort tileId)
    {
        for (int index = 0; index < ids.Count; index++)
        {
            if (ids[index] == tileId)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>移除首个匹配的物理牌 id；不存在返回 false。</summary>
    /// <param name="ids">牌 id 列表，原地修改。</param>
    /// <param name="tileId">要移除的牌。</param>
    /// <returns>移除返回 true。</returns>
    private static bool RemoveFirst(List<ushort> ids, ushort tileId)
    {
        int index = ids.IndexOf(tileId);
        if (index < 0)
        {
            return false;
        }

        ids.RemoveAt(index);
        return true;
    }

    /// <summary>累积的一条副露：种类、物理牌 id 与来源座位；补杠原地升级，不新增项。</summary>
    private sealed class MeldView
    {
        public MeldView(MeldKind kind, byte targetSeat, IReadOnlyList<ushort> tileIds)
        {
            Kind = kind;
            TargetSeat = targetSeat;
            TileIds = new List<ushort>(tileIds);
        }

        public MeldKind Kind { get; set; }

        public byte TargetSeat { get; set; }

        public List<ushort> TileIds { get; }
    }

    /// <summary>马牌表的一项：马牌座位与物理牌 id。</summary>
    private readonly record struct HorseView(byte Seat, ushort TileId);
}

