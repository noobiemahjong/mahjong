using System.Text;
using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Stream;

namespace Mahjong.Client.View;

/// <summary>
/// 回放视图：按回放帧中的会话事件累积显示状态，再投影成 <see cref="TableViewState"/>。
/// 只读事件载荷，不跑 Flow、不建 <see cref="GameState"/>、不持有 <see cref="GameSession"/>；
/// 同一段帧序列重置后重放两次得到同一快照。四家手牌都累积真牌面，座位 0 之外只经 <see cref="PlayerView.HandTiles"/> 暴露。
/// 马牌表只累积、不参与渲染（T-3 §3 行 13），快照不暴露；座位状态表经 <see cref="PlayerView.SeatState"/> 暴露。
/// 载荷按语义范围校验：座号必须 0–3、物理牌 id 必须 1–136；结构合法但语义非法的帧只跳过、不抛异常；
/// 载荷读取失败（长度/UTF-8/名次等）按损坏处理：跳过该事件，不抛给宿主。逐事件规则见 <see cref="ApplyRange"/> 的备注。
/// </summary>
public sealed class ReplayView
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

    /// <summary>马牌表：只累积、不参与渲染（T-3 §3 行 13）；快照层没有对应字段，不扩公开面。</summary>
    private readonly List<HorseView> _horses = [];

    private readonly int[] _scores = new int[SeatCount];

    /// <summary>座位状态表：按 `0x19 SeatStateChanged` 累积，只经 <see cref="PlayerView.SeatState"/>/<see cref="PlayerView.IsOnline"/> 暴露。</summary>
    private readonly byte[] _seatStates = new byte[SeatCount];

    private byte _roundNo;
    private byte _bankerSeat;
    private ushort _wallCount;

    /// <summary>当前行动座位；从未收到 RoundStarted/TurnStarted 时为 <see cref="NoCurrentSeat"/>。</summary>
    private byte _currentSeat = NoCurrentSeat;

    private string _statusLine = string.Empty;

    /// <summary>创建回放视图。</summary>
    /// <param name="content">内容目录：牌面标签、鬼牌判定与手牌展示序都取它。</param>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> 为 null。</exception>
    public ReplayView(ContentCatalog content)
    {
        ArgumentNullException.ThrowIfNull(content);

        _content = content;
        for (int seat = 0; seat < SeatCount; seat++)
        {
            _hands[seat] = [];
            _melds[seat] = [];
            _discards[seat] = [];
        }
    }

    /// <summary>打开/重放期间被按损坏跳过的事件数；宿主可据此提示数据异常。</summary>
    public int SkippedFrameCount { get; private set; }

    /// <summary>清空全部累积状态；静默重放从文件头开始前调用。</summary>
    public void Reset()
    {
        SkippedFrameCount = 0;
        for (int seat = 0; seat < SeatCount; seat++)
        {
            _hands[seat].Clear();
            _melds[seat].Clear();
            _discards[seat].Clear();
            _scores[seat] = 0;
            _seatStates[seat] = 0;
        }

        _horses.Clear();
        _roundNo = 0;
        _bankerSeat = 0;
        _wallCount = 0;
        _currentSeat = NoCurrentSeat;
        _statusLine = string.Empty;
    }

    /// <summary>按文件顺序逐帧累积；已累积的帧不会被回退，回退由调用方 <see cref="Reset"/> 后重新喂入实现。</summary>
    /// <param name="frames">从文件头到目标帧的帧序列，顺序同回放 Body。</param>
    /// <remarks>
    /// 结构合法但语义非法的帧不抛异常，只跳过：座号不在 0–3 的事件整条跳过；
    /// <c>Deal</c> / <c>HandSync</c> 逐项丢弃牌 id 不在 1–136 的牌，余项仍替换手牌；
    /// <c>Drew</c> 的牌 id 非法时不加牌，但仍更新余牌与状态行（与 <c>TileId = -1</c> 的既有降级一致）；
    /// <c>Discarded</c> 的牌 id 非法时整条跳过（不撤手牌、不落位、不改状态行，状态行需要合法牌面标签）；
    /// <c>Meld</c> 的座号或目标座越界、牌 id 含非法项或牌 id 为空时整条跳过，不做部分应用。
    /// 载荷非法按损坏处理：每个事件的「读载荷 + 状态转移」在同一个异常边界内执行，
    /// <c>InvalidDataException</c> / <c>ArgumentException</c>（含 <c>ArgumentOutOfRangeException</c>）/
    /// <c>IndexOutOfRangeException</c> / <c>OverflowException</c> 只跳过该事件、不抛给宿主；
    /// 读取与校验都发生在状态变更之前，跳过即等于该事件从未发生。其它异常照常上抛，不掩盖真 bug。
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="frames"/> 为 null。</exception>
    public void ApplyRange(IReadOnlyList<ReplayFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);

        for (int index = 0; index < frames.Count; index++)
        {
            ApplyFrame(frames[index]);
        }
    }

    /// <summary>
    /// 只改状态行文案，供宿主写拖动预览（<c>跳至第 {t} 帧</c>）；不动累积状态。
    /// 下一次 <see cref="Reset"/> 或事件转移会覆盖它，状态行因此只有本类一个来源。
    /// </summary>
    /// <param name="statusLine">预览文案。</param>
    /// <exception cref="ArgumentNullException"><paramref name="statusLine"/> 为 null。</exception>
    public void SetStatusLine(string statusLine)
    {
        ArgumentNullException.ThrowIfNull(statusLine);

        _statusLine = statusLine;
    }

    /// <summary>
    /// 投影当前累积为牌桌快照：观察者固定座位 0，四家都给真手牌，无选中、无可用动作。
    /// </summary>
    /// <returns>本帧的只读牌桌快照。</returns>
    public TableViewState Build()
    {
        // 四家都给真手牌（T-3 §5）：座位 0 另给展示序 Hand，其余座只经 HandTiles 暴露。
        var players = new PlayerView[SeatCount];
        for (byte seat = 0; seat < SeatCount; seat++)
        {
            // 观察者固定座位 0，相对座位与座位号同值。
            byte seatState = _seatStates[seat];
            players[seat] = new PlayerView(
                seat,
                seat,
                PlayerName(seat),
                (short)_scores[seat],
                _bankerSeat == seat,
                _currentSeat == seat,
                _hands[seat].Count,
                ProjectMelds(seat),
                ProjectDiscards(seat),
                ProjectHandTiles(seat),
                Array.Empty<TileView>(),
                (SeatState)seatState,
                seatState == (byte)SeatState.Online);
        }

        return new TableViewState(
            _roundNo,
            0,
            _wallCount,
            players,
            BuildHand(),
            null,
            Array.Empty<CommandVerb>(),
            _statusLine);
    }

    /// <summary>把回放帧的种类换算到会话域再读取载荷：两域数值不同，Client 用不到 internal 的映射表。</summary>
    /// <param name="kind">回放帧的流事件种类。</param>
    /// <returns>同语义的会话事件种类。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> 不在回放允许的事件种类内。</exception>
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
        _ => throw new ArgumentOutOfRangeException(
            nameof(kind),
            kind,
            "回放帧种类必须是已定义的 StreamEventKind。"),
    };

    /// <summary>
    /// 逐帧异常边界：读载荷与状态转移放在同一个边界内，载荷非法按损坏处理——跳过该事件，不抛给宿主。
    /// </summary>
    /// <param name="frame">一帧回放事件。</param>
    private void ApplyFrame(ReplayFrame frame)
    {
        try
        {
            ApplyEvent(frame);
        }
        catch (Exception exception) when (IsCorruptPayload(exception))
        {
            // 读取与校验都在状态变更之前，跳过即等于该事件从未发生：不部分应用、不改状态。
            SkippedFrameCount++;
        }
    }

    /// <summary>按事件逐行转移累积状态；13 类事件对应 T-3 §3 转移表。</summary>
    /// <param name="frame">一帧回放事件。</param>
    private void ApplyEvent(ReplayFrame frame)
    {
        SessionEventKind kind = ToSessionKind(frame.Kind);

        // seq/tick 只作为读取器载体的必填字段：回放 Body 没有事件序号，顶层帧序号即虚拟 tick。
        var sessionEvent = new SessionEvent(frame.FrameIndex, frame.FrameIndex, kind, frame.Payload);
        switch (kind)
        {
            case SessionEventKind.RoundStarted:
            {
                RoundStartedPayload payload = SessionEventPayloadReader.ReadRoundStarted(sessionEvent);
                if (!IsValidSeat(payload.BankerSeat))
                {
                    // 语义非法的庄家座：整条跳过，不清局、不改局号/余牌/行动座位。
                    break;
                }

                ClearRound();
                _roundNo = payload.RoundNo;
                _bankerSeat = payload.BankerSeat;
                _wallCount = payload.WallCount;
                _currentSeat = payload.BankerSeat;
                _statusLine = $"第 {payload.RoundNo}/8 局 庄{payload.BankerSeat + 1}";
                break;
            }

            case SessionEventKind.TurnStarted:
            {
                TurnStartedPayload payload = SessionEventPayloadReader.ReadTurnStarted(sessionEvent);
                if (!IsValidSeat(payload.Seat))
                {
                    // 语义非法的行动座：整条跳过，不改行动座位与状态行。
                    break;
                }

                _currentSeat = payload.Seat;
                _statusLine = "行动：" + PlayerName(payload.Seat);
                break;
            }

            case SessionEventKind.Deal:
            {
                DealPayload payload = SessionEventPayloadReader.ReadDeal(sessionEvent);
                SetHand(payload.Seat, payload.TileIds);
                break;
            }

            case SessionEventKind.HandSync:
            {
                HandSyncPayload payload = SessionEventPayloadReader.ReadHandSync(sessionEvent);
                SetHand(payload.Seat, payload.TileIds);
                break;
            }

            case SessionEventKind.Drew:
            {
                DrewPayload payload = SessionEventPayloadReader.ReadDrew(sessionEvent);
                if (!IsValidSeat(payload.Seat))
                {
                    // 语义非法的座号：整条跳过，余牌与状态行都不动。
                    break;
                }

                if (IsValidTileId(payload.TileId))
                {
                    _hands[payload.Seat].Add((ushort)payload.TileId);
                }

                // 牌 id 非法只是这一张不可信：余牌与状态行仍推进（既有降级口径）。
                _wallCount = payload.WallCount;
                _statusLine = "摸牌";
                break;
            }

            case SessionEventKind.Discarded:
            {
                DiscardedPayload payload = SessionEventPayloadReader.ReadDiscarded(sessionEvent);
                if (!IsValidSeat(payload.Seat) || !IsValidTileId(payload.TileId))
                {
                    // 语义非法：整条跳过——不撤手牌、不落位、不改状态行（状态行需要合法牌面标签）。
                    break;
                }

                RemoveFirst(_hands[payload.Seat], payload.TileId);

                // slot 是该座弃牌列表的稠密下标：列表被鸣牌压缩后长度已变，
                // 落位按当前长度重算，不按旧 slot 建稀疏表。
                List<ushort> discards = _discards[payload.Seat];
                int slot = payload.Slot > discards.Count ? discards.Count : payload.Slot;
                discards.Insert(slot, payload.TileId);
                _statusLine = "打 " + TableViewProjection.LabelOfCardId(_content, payload.TileId);
                break;
            }

            case SessionEventKind.Meld:
            {
                MeldPayload payload = SessionEventPayloadReader.ReadMeld(sessionEvent);
                ApplyMeld(payload);
                break;
            }

            case SessionEventKind.RequestOpened:
            case SessionEventKind.RequestClosed:
                // 回放不响应请求：不建 HUD 选中、不置可用动作，只按事件推进牌面。
                break;

            case SessionEventKind.RoundEnded:
            {
                RoundEndedPayload payload = SessionEventPayloadReader.ReadRoundEnded(sessionEvent);
                for (int seat = 0; seat < SeatCount; seat++)
                {
                    _scores[seat] += payload.ScoreDelta[seat];
                }

                break;
            }

            case SessionEventKind.GameEnded:
            {
                GameEndedPayload payload = SessionEventPayloadReader.ReadGameEnded(sessionEvent);
                for (int seat = 0; seat < SeatCount; seat++)
                {
                    _scores[seat] = payload.TotalScores[seat];
                }

                break;
            }

            case SessionEventKind.SeatStateChanged:
            {
                SeatStateChangedPayload payload = SessionEventPayloadReader.ReadSeatStateChanged(sessionEvent);
                if (!IsValidSeat(payload.Seat))
                {
                    // 语义非法的座号：整条跳过，不写座位状态表。
                    break;
                }

                _seatStates[payload.Seat] = payload.State;
                break;
            }

            case SessionEventKind.HorseRevealed:
            {
                HorseRevealedPayload payload = SessionEventPayloadReader.ReadHorseRevealed(sessionEvent);
                if (!IsValidSeat(payload.HorseSeat) || !IsValidTileId(payload.TileId))
                {
                    // 语义非法的马牌：整条跳过，不入马牌表。
                    break;
                }

                _horses.Add(new HorseView(payload.HorseSeat, payload.TileId));
                break;
            }
        }
    }

    /// <summary>
    /// 副露转移：先移走手牌中本座持有的牌（补杠只有第 4 张在手里），
    /// 被鸣张从目标座弃牌区移除（其后下标左移即压缩）；补杠按牌种把既有碰原地升级，其余三种追加一项。
    /// 座号或目标座越界、牌 id 不在 1–136、牌 id 为空时整条跳过，先校验后变更，不做部分应用。
    /// 补杠没有同牌种的既有碰时同样整条跳过：不追加伪副露（不新增项），手牌/弃牌/状态行也不动。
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

        // 补杠只升级该座既有的碰：先找目标再动牌，没有同牌种的碰就整条跳过——
        // 既不追加一项（T-3 §3「不新增项」），也不会留下「牌被移走却没有副露」的半状态。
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
            _statusLine = TableViewProjection.MeldAbbreviation(payload.Kind);
            return;
        }

        if (payload.TargetSeat != Meld.NoTargetSeat)
        {
            RemoveClaimedDiscard(payload.TargetSeat, tileIds);
        }

        _melds[payload.Seat].Add(new MeldView(payload.Kind, payload.TargetSeat, tileIds));
        _statusLine = TableViewProjection.MeldAbbreviation(payload.Kind);
    }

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

    /// <summary>一局开始只清空牌面累积（手牌/副露/弃牌），总分与座位状态跨局保留。</summary>
    private void ClearRound()
    {
        for (int seat = 0; seat < SeatCount; seat++)
        {
            _hands[seat].Clear();
            _melds[seat].Clear();
            _discards[seat].Clear();
        }
    }

    /// <summary>座位 0 的手牌：按展示序排列，槽位回填累积下标。</summary>
    /// <returns>展示序手牌；空手牌返回空集合。</returns>
    private IReadOnlyList<HandTileView> BuildHand()
    {
        List<ushort> accumulated = _hands[0];
        if (accumulated.Count == 0)
        {
            return Array.Empty<HandTileView>();
        }

        var tiles = new Tile[accumulated.Count];
        for (int index = 0; index < tiles.Length; index++)
        {
            tiles[index] = TileOf(accumulated[index]);
        }

        IReadOnlyList<Tile> sorted = HandOrdering.SortedForDisplay(tiles, _content.Joker);
        var hand = new HandTileView[sorted.Count];
        for (int index = 0; index < sorted.Count; index++)
        {
            Tile tile = sorted[index];
            hand[index] = new HandTileView(
                tile.Id,
                TableViewProjection.LabelOfCardId(_content, tile.Id),
                IsJoker(tile.Id),
                IndexOfId(accumulated, tile.Id));
        }

        return hand;
    }

    /// <summary>该座手牌真牌面，顺序同累积（摸牌先后）；本地投影不填该项。</summary>
    /// <param name="seat">座位。</param>
    /// <returns>牌面快照；空手牌返回空集合。</returns>
    private IReadOnlyList<TileView> ProjectHandTiles(byte seat)
    {
        List<ushort> hand = _hands[seat];
        if (hand.Count == 0)
        {
            return Array.Empty<TileView>();
        }

        var views = new TileView[hand.Count];
        for (int index = 0; index < hand.Count; index++)
        {
            ushort tileId = hand[index];
            views[index] = new TileView(tileId, TableViewProjection.LabelOfCardId(_content, tileId), IsJoker(tileId));
        }

        return views;
    }

    /// <summary>该座副露：一项一个副露，文本是种类缩写加每张牌标签。</summary>
    /// <param name="seat">座位。</param>
    /// <returns>副露快照；无副露返回空集合。</returns>
    private IReadOnlyList<TileView> ProjectMelds(byte seat)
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

            views[index] = new TileView(meld.TileIds[0], text.ToString(), false);
        }

        return views;
    }

    /// <summary>该座弃牌区，下标即稠密槽位。</summary>
    /// <param name="seat">座位。</param>
    /// <returns>弃牌快照；无弃牌返回空集合。</returns>
    private IReadOnlyList<TileView> ProjectDiscards(byte seat)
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
            views[index] = new TileView(tileId, TableViewProjection.LabelOfCardId(_content, tileId), IsJoker(tileId));
        }

        return views;
    }

    /// <summary>显示名按 D-M1-12：座位 s 的玩家名是 <c>玩家{s+1}</c>。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>玩家名。</returns>
    private static string PlayerName(byte seat) => $"玩家{seat + 1}";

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

    /// <summary>物理牌 id 到带牌种的牌对象。</summary>
    /// <param name="tileId">物理牌 id。</param>
    /// <returns>牌对象。</returns>
    private Tile TileOf(ushort tileId) => new(tileId, _content.GetTileType(ToTypeId(tileId)));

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
