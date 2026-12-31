using System.Text;
using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;

namespace Mahjong.Client.View;

/// <summary>
/// 从权威 <see cref="GameSession"/> 投影 <see cref="TableViewState"/>：一次读取 State 与开放请求，
/// 不缓存局面、不从事件重放累计。手牌展示序只走 <see cref="HandOrdering"/>，槽位回填原 Hand 下标。
/// </summary>
internal static class TableViewProjection
{
    /// <summary>固定顺序的动作列表；按钮启用与视图输出都按它排列。</summary>
    private const int ActionCount = 5;

    /// <summary>按相对座位取显示名：1 下家、2 对家、3 上家。</summary>
    public static string RelativeName(int relativeSeat) => relativeSeat switch
    {
        0 => "你",
        1 => "下家",
        2 => "对家",
        3 => "上家",
        _ => "座位",
    };

    /// <summary>请求位集是否允许该动词；命令构造与按钮启用共用。</summary>
    public static bool IsAllowed(AllowedVerbs allowed, CommandVerb verb) => verb switch
    {
        CommandVerb.Discard => (allowed & AllowedVerbs.Discard) != 0,
        CommandVerb.Pong => (allowed & AllowedVerbs.Pong) != 0,
        CommandVerb.Kong => (allowed & AllowedVerbs.Kong) != 0,
        CommandVerb.Win => (allowed & AllowedVerbs.Win) != 0,
        CommandVerb.Pass => (allowed & AllowedVerbs.Pass) != 0,
        _ => false,
    };

    /// <summary>牌种到中文标签：万 1万-9万、筒 1筒-9筒、条 1条-9条、风 东风/南风/西风/北风、箭 红中/发财/白板。</summary>
    public static string Label(TileType type) => type.Suit switch
    {
        // SuitType.Character/Dot/Bamboo 依次是万/筒/条（见 TileTypes.cs）。
        SuitType.Character => $"{type.Rank}万",
        SuitType.Dot => $"{type.Rank}筒",
        SuitType.Bamboo => $"{type.Rank}条",
        SuitType.Wind => type.Rank switch { 1 => "东风", 2 => "南风", 3 => "西风", _ => "北风" },
        SuitType.Dragon => type.Rank switch { 1 => "红中", 2 => "发财", _ => "白板" },
        _ => "？？",
    };

    /// <summary>副露种类中文名，用于副露展示文本与状态行。</summary>
    public static string MeldAbbreviation(MeldKind kind) => kind switch
    {
        MeldKind.Pong => "碰",
        MeldKind.KongExposed => "明杠",
        MeldKind.KongConcealed => "暗杠",
        MeldKind.KongSupplement => "补杠",
        _ => "副露",
    };

    /// <summary>按牌种 id 取标签；用于事件里的物理牌 id（未知 id 返回 ??）。</summary>
    public static string LabelOfCardId(ContentCatalog content, ushort cardId)
    {
        if (cardId == 0)
        {
            return "??";
        }

        // 物理 id 1-136 由 typeId*4+copy+1 生成，整除 4 反推牌种 id。
        return Label(content.GetTileType((ushort)((cardId - 1) / 4)));
    }

    /// <summary>
    /// 把请求的 Allowed 位集按固定顺序映射成动作列表。
    /// 响应窗口的 Kong 位比候选实际合法性宽（Core 对全体候选恒置 Kong），调用方需用校验器收窄。
    /// </summary>
    public static IReadOnlyList<CommandVerb> MapAllowedActions(AllowedVerbs allowed)
    {
        var verbs = new List<CommandVerb>(ActionCount);
        for (int index = 0; index < ActionCount; index++)
        {
            CommandVerb verb = VerbAt(index);
            if (IsAllowed(allowed, verb))
            {
                verbs.Add(verb);
            }
        }

        return verbs;
    }

    /// <summary>全景/观战视角座位：不索引 <see cref="GameState.Players"/>、不做相对座换算（D-M2-20）。</summary>
    public const byte PanoramaSeat = byte.MaxValue;

    /// <summary>
    /// 投影一帧：<paramref name="viewerSeat"/> 取 0–3 或 255。
    /// 0–3 时四家固定 4 项按下标=相对座位，自己手牌展示序经 HandOrdering；
    /// 255（全景/观战）时下标=绝对座位、姓名不相对化、自己手牌为空，且不索引 <c>Players[255]</c>。
    /// 他人手牌只有 HandCount（<see cref="PlayerView.HandTiles"/> 恒空，真牌面只由回放视图填）；
    /// <see cref="PlayerView.RevealedTiles"/> 由会话侧无来源，投影恒空（消费方填）；
    /// 按钮启用由调用方从开放请求 Allowed 映射后传入。
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="viewerSeat"/> 不在 0–3 且不是 255。</exception>
    public static TableViewState Project(
        GameSession session,
        ContentCatalog content,
        byte viewerSeat,
        ushort? selectedTileId,
        string statusLine,
        IReadOnlyList<CommandVerb> enabledActions,
        IReadOnlyList<ushort>? avatarIds = null,
        IReadOnlyList<string>? playerNames = null,
        IReadOnlyList<TileView>? horseTiles = null,
        int countdownSeconds = -1,
        string? spectatorModeLabel = null,
        IReadOnlyList<IReadOnlyList<TileView>>? revealedBySeat = null,
        TenpaiHintBuilder? tenpaiBuilder = null,
        bool tenpaiInRound = true,
        ushort? optimisticDiscardTileId = null,
        Func<byte, RoundContinueBadge>? getRoundContinueBadge = null,
        IReadOnlyList<bool>? isBotBySeat = null,
        bool isRobbingKongPrompt = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        TileType currentJoker = session.CurrentJoker;
        bool jokerActive = IsJokerActive(currentJoker);
        JokerRule activeJokerRule = jokerActive
            ? new JokerRule(JokerMode.FixedType, currentJoker)
            : new JokerRule(JokerMode.None, null);
        TileView? jokerTile = jokerActive
            ? new TileView(0, Label(currentJoker), IsJoker: true, currentJoker)
            : null;
        TileView? indicatorTile = session.CurrentJokerIndicator is { IsUnknown: false } ind
            ? new TileView(ind.Id, Label(ind.Type), IsJoker: false, ind.Type)
            : null;
        ushort? lastDiscardTileId = optimisticDiscardTileId
            ?? (session.LastDiscard is { } last && !last.Tile.IsUnknown ? last.Tile.Id : null);
        var lastDrawnBySeat = new ushort?[GameState.PlayerCount];
        var hasDrawnBySeat = new bool[GameState.PlayerCount];
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            Tile? drawn = session.GetDrawnTile(seat);
            hasDrawnBySeat[seat] = drawn is not null;
            lastDrawnBySeat[seat] = drawn is { IsUnknown: false } known ? known.Id : null;
        }

        return Project(
            session.State,
            session.GetSeatState,
            content,
            viewerSeat,
            selectedTileId,
            statusLine,
            enabledActions,
            avatarIds,
            playerNames,
            horseTiles,
            lastDiscardTileId,
            countdownSeconds,
            spectatorModeLabel,
            revealedBySeat,
            lastDrawnBySeat,
            hasDrawnBySeat,
            tenpaiBuilder,
            tenpaiInRound,
            session.Rules,
            activeJokerRule,
            jokerTile,
            indicatorTile,
            optimisticDiscardTileId,
            getRoundContinueBadge,
            isBotBySeat,
            isRobbingKongPrompt,
            session.PendingSupplementKong);
    }

    /// <summary>
    /// 从会话桌面提示态投影本局已翻出的马牌视图（过滤未知牌；未翻出或全未知返回 null）。
    /// </summary>
    public static IReadOnlyList<TileView>? ProjectHorseViews(
        GameSession session,
        ContentCatalog content,
        sbyte roundWinnerSeat)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(content);

        IReadOnlyList<(byte HorseSeat, Tile Tile)> horses = session.RoundHorses;
        if (horses.Count == 0)
        {
            return null;
        }

        TileType currentJoker = session.CurrentJoker;
        bool jokerActive = IsJokerActive(currentJoker);
        var views = new List<TileView>(horses.Count);
        for (int index = 0; index < horses.Count; index++)
        {
            (byte horseSeat, Tile tile) = horses[index];
            if (tile.IsUnknown)
            {
                continue;
            }

            TileType type = content.GetTileType((ushort)((tile.Id - 1) / 4));
            bool isJoker = jokerActive && currentJoker.Id == type.Id;
            views.Add(new TileView(
                tile.Id,
                Label(type),
                isJoker,
                type,
                IsWinning: roundWinnerSeat >= 0 && horseSeat == roundWinnerSeat));
        }

        return views.Count == 0 ? null : views;
    }

    /// <summary>统计指定赢家座位在当前局已翻马牌中的中马数。</summary>
    public static int CountHorseHits(GameSession session, byte winnerSeat)
    {
        ArgumentNullException.ThrowIfNull(session);

        IReadOnlyList<(byte HorseSeat, Tile Tile)> horses = session.RoundHorses;
        int count = 0;
        for (int index = 0; index < horses.Count; index++)
        {
            if (horses[index].HorseSeat == winnerSeat)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// 从统一 <see cref="GameState"/> 投影牌桌快照（单机、镜像、观战与全景回放共用）。
    /// <paramref name="viewerSeat"/> 为 255（全景）时若某座手牌含已揭示真牌，则自动投影至 <see cref="PlayerView.HandTiles"/>。
    /// </summary>
    public static TableViewState Project(
        GameState state,
        Func<byte, SeatState> getSeatState,
        ContentCatalog content,
        byte viewerSeat,
        ushort? selectedTileId,
        string statusLine,
        IReadOnlyList<CommandVerb> enabledActions,
        IReadOnlyList<ushort>? avatarIds = null,
        IReadOnlyList<string>? playerNames = null,
        IReadOnlyList<TileView>? horseTiles = null,
        ushort? lastDiscardTileId = null,
        int countdownSeconds = -1,
        string? spectatorModeLabel = null,
        IReadOnlyList<IReadOnlyList<TileView>>? revealedBySeat = null,
        IReadOnlyList<ushort?>? lastDrawnBySeat = null,
        IReadOnlyList<bool>? hasDrawnBySeat = null,
        TenpaiHintBuilder? tenpaiBuilder = null,
        bool tenpaiInRound = true,
        MatchRules? rules = null,
        JokerRule? activeJokerOverride = null,
        TileView? jokerTile = null,
        TileView? jokerIndicatorTile = null,
        ushort? optimisticDiscardTileId = null,
        Func<byte, RoundContinueBadge>? getRoundContinueBadge = null,
        IReadOnlyList<bool>? isBotBySeat = null,
        bool isRobbingKongPrompt = false,
        (byte Seat, Tile Tile)? pendingSupplementKong = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(getSeatState);
        ArgumentNullException.ThrowIfNull(content);

        MatchRules effectiveRules = rules ?? MatchRules.FromContent(content);
        JokerRule effectiveJoker = activeJokerOverride ?? content.Joker;
        TileType? effectiveJokerType = effectiveJoker.Mode == JokerMode.FixedType && effectiveJoker.Type is { } jt && IsJokerActive(jt)
            ? jt
            : null;
        if (jokerTile is null && effectiveJokerType is { } jType)
        {
            jokerTile = new TileView(0, Label(jType), IsJoker: true, jType);
        }

        bool panorama = viewerSeat == PanoramaSeat;
        if (!panorama && viewerSeat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(viewerSeat),
                viewerSeat,
                "视角座位必须是 0–3 或 255。");
        }

        Tile? optimisticTile = null;
        if (!panorama && optimisticDiscardTileId is { } optId)
        {
            foreach (Tile candidate in state.Players[viewerSeat].Hand.Items)
            {
                if (!candidate.IsUnknown && candidate.Id == optId)
                {
                    optimisticTile = candidate;
                    break;
                }
            }
        }

        var players = new PlayerView[GameState.PlayerCount];
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            PlayerState player = state.Players[seat];
            bool applyOptimistic = optimisticTile is not null && seat == viewerSeat;
            int viewIndex = panorama
                ? seat
                : (seat - viewerSeat + GameState.PlayerCount) % GameState.PlayerCount;
            SeatState seatState = getSeatState(seat);
            ushort avatarId = avatarIds is not null && seat < avatarIds.Count ? avatarIds[seat] : (ushort)(seat + 1);
            string name = playerNames is not null && seat < playerNames.Count && !string.IsNullOrWhiteSpace(playerNames[seat])
                ? playerNames[seat]
                : (panorama ? SeatName(seat) : RelativeName(viewIndex));
            IReadOnlyList<TileView> revealed = revealedBySeat is not null && seat < revealedBySeat.Count
                ? revealedBySeat[seat]
                : Array.Empty<TileView>();
            ushort? lastDrawnTileId = applyOptimistic
                ? null
                : (lastDrawnBySeat is not null && seat < lastDrawnBySeat.Count
                    ? lastDrawnBySeat[seat]
                    : null);
            bool hasDrawnTile = !applyOptimistic
                && ((hasDrawnBySeat is not null && seat < hasDrawnBySeat.Count && hasDrawnBySeat[seat])
                    || lastDrawnTileId is not null);
            IReadOnlyList<TileView> handTiles = panorama
                ? ProjectVisibleHandTiles(player, effectiveJoker, lastDrawnTileId)
                : Array.Empty<TileView>();
            IReadOnlyList<TileView> discards = applyOptimistic && optimisticTile is { } optTile
                ? ProjectDiscardsWithExtra(player, effectiveJokerType, optTile)
                : ProjectDiscards(player, effectiveJokerType);
            int handCount = applyOptimistic ? Math.Max(0, player.Hand.Count - 1) : player.Hand.Count;
            Tile? pendingKongTile = pendingSupplementKong is { } pending && pending.Seat == seat
                ? pending.Tile
                : null;
            if (pendingKongTile is not null)
            {
                handCount = Math.Max(0, handCount - 1);
            }

            players[viewIndex] = new PlayerView(
                player.Seat,
                (byte)viewIndex,
                name,
                player.Score,
                player.IsBanker,
                state.CurrentSeat == player.Seat,
                handCount,
                ProjectMelds(player),
                discards,
                handTiles,
                revealed,
                seatState,
                seatState == SeatState.Online,
                avatarId,
                ProjectMeldGroups(player, effectiveJokerType, viewerSeat, pendingKongTile),
                lastDrawnTileId,
                hasDrawnTile,
                getRoundContinueBadge?.Invoke(seat) ?? RoundContinueBadge.None,
                isBotBySeat is not null && seat < isBotBySeat.Count && isBotBySeat[seat]);
        }

        ushort? selfLastDrawnTileId = optimisticTile is not null
            ? null
            : (panorama
                ? (lastDrawnBySeat is not null && lastDrawnBySeat.Count > 0 ? lastDrawnBySeat[0] : null)
                : (lastDrawnBySeat is not null && viewerSeat < lastDrawnBySeat.Count ? lastDrawnBySeat[viewerSeat] : null));
        ushort? selfExcludedTileId = optimisticTile?.Id;
        if (!panorama && pendingSupplementKong is { } selfPending && selfPending.Seat == viewerSeat && !selfPending.Tile.IsUnknown)
        {
            selfExcludedTileId = selfPending.Tile.Id;
        }

        IReadOnlyList<HandTileView> selfHand = panorama
            ? ProjectHand(state.Players[0], effectiveJoker, selfLastDrawnTileId)
            : ProjectHand(state.Players[viewerSeat], effectiveJoker, selfLastDrawnTileId, selfExcludedTileId);

        return new TableViewState(
            state.RoundNo,
            viewerSeat,
            (ushort)state.Wall.Count,
            players,
            selfHand,
            selectedTileId,
            enabledActions,
            statusLine,
            horseTiles,
            lastDiscardTileId,
            countdownSeconds,
            spectatorModeLabel,
            panorama || tenpaiBuilder is null
                ? null
                : BuildTenpai(tenpaiBuilder, state, viewerSeat, effectiveJokerType, effectiveRules, enabledActions, tenpaiInRound),
            effectiveRules.TotalRounds,
            jokerTile,
            jokerIndicatorTile,
            isRobbingKongPrompt);
    }

    /// <summary>
    /// 单机/联机路径的听牌提示：己方手牌/副露取权威或镜像状态，可见张数 = 己方手牌 + 公共揭示区 + 四家全部副露 + 四家弃牌；
    /// 出牌回合与 <c>HasEnabled(CommandVerb.Discard)</c> 同源。
    /// </summary>
    private static TenpaiHint? BuildTenpai(
        TenpaiHintBuilder builder,
        GameState state,
        byte viewerSeat,
        TileType? effectiveJoker,
        MatchRules rules,
        IReadOnlyList<CommandVerb> enabledActions,
        bool inRound)
    {
        PlayerState self = state.Players[viewerSeat];
        int[] visible = new int[VisibleTileCounter.TileTypeCount];
        foreach (Tile tile in self.Hand.Items)
        {
            if (tile.IsUnknown)
            {
                return null;
            }

            VisibleTileCounter.Add(visible, tile.Type.Id);
        }

        foreach (Tile tile in state.Revealed.Items)
        {
            if (!tile.IsUnknown)
            {
                VisibleTileCounter.Add(visible, tile.Type.Id);
            }
        }

        foreach (PlayerState player in state.Players)
        {
            foreach (Meld meld in player.Melds)
            {
                foreach (Tile tile in meld.Tiles)
                {
                    if (!tile.IsUnknown)
                    {
                        VisibleTileCounter.Add(visible, tile.Type.Id);
                    }
                }
            }

            foreach (Tile tile in player.Discards.Items)
            {
                if (!tile.IsUnknown)
                {
                    VisibleTileCounter.Add(visible, tile.Type.Id);
                }
            }
        }

        bool discardTurn = false;
        for (int index = 0; index < enabledActions.Count; index++)
        {
            discardTurn |= enabledActions[index] == CommandVerb.Discard;
        }

        return builder.Build(
            self.Hand.Items,
            self.Melds,
            visible,
            effectiveJoker ?? default,
            discardTurn,
            inRound,
            rules.TilePool,
            rules.IsTileTypeInPool);
    }

    /// <summary>全景/观战视角的座位名：按绝对座位编号，不用「你/下家/对家/上家」。</summary>
    private static string SeatName(int seat) => $"{seat + 1}号位";

    private static IReadOnlyList<HandTileView> ProjectHand(
        PlayerState player,
        JokerRule joker,
        ushort? lastDrawnTileId,
        ushort? excludedTileId = null)
    {
        if (player.Hand.Items.Count == 0)
        {
            return Array.Empty<HandTileView>();
        }

        var known = new List<Tile>(player.Hand.Items.Count);
        foreach (Tile tile in player.Hand.Items)
        {
            if (!tile.IsUnknown && tile.Id != excludedTileId)
            {
                known.Add(tile);
            }
        }

        if (known.Count == 0)
        {
            return Array.Empty<HandTileView>();
        }

        IReadOnlyList<Tile> ordered = OrderForTableDisplay(known, joker, lastDrawnTileId);
        var hand = new HandTileView[ordered.Count];
        for (int index = 0; index < ordered.Count; index++)
        {
            Tile tile = ordered[index];
            // 展示序下标不是槽位：槽位回填该牌在 PlayerState.Hand 里的真实下标。
            hand[index] = new HandTileView(
                tile.Id,
                Label(tile.Type),
                IsJoker(tile, joker.Type),
                player.Hand.IndexOf(tile),
                tile.Type);
        }

        return hand;
    }

    private static IReadOnlyList<TileView> ProjectVisibleHandTiles(
        PlayerState player,
        JokerRule joker,
        ushort? lastDrawnTileId)
    {
        if (player.Hand.Items.Count == 0)
        {
            return Array.Empty<TileView>();
        }

        var known = new List<Tile>(player.Hand.Items.Count);
        foreach (Tile tile in player.Hand.Items)
        {
            if (!tile.IsUnknown)
            {
                known.Add(tile);
            }
        }

        if (known.Count == 0)
        {
            return Array.Empty<TileView>();
        }

        IReadOnlyList<Tile> ordered = OrderForTableDisplay(known, joker, lastDrawnTileId);
        var result = new TileView[ordered.Count];
        for (int index = 0; index < ordered.Count; index++)
        {
            Tile tile = ordered[index];
            result[index] = new TileView(tile.Id, Label(tile.Type), IsJoker(tile, joker.Type), tile.Type);
        }

        return result;
    }

    internal static IReadOnlyList<Tile> OrderForTableDisplay(
        IEnumerable<Tile> tiles,
        JokerRule joker,
        ushort? lastDrawnTileId)
    {
        IReadOnlyList<Tile> sorted = HandOrdering.SortedForDisplay(tiles, joker);
        if (sorted.Count == 0)
        {
            return sorted;
        }

        TileType? jokerType = joker.Type;
        var jokers = new List<Tile>();
        var normals = new List<Tile>(sorted.Count);
        Tile? drawnTile = null;

        for (int index = 0; index < sorted.Count; index++)
        {
            Tile tile = sorted[index];
            if (drawnTile is null && lastDrawnTileId is { } drawnId && tile.Id == drawnId)
            {
                drawnTile = tile;
                continue;
            }

            if (jokerType is { } jt && tile.Type.Id == jt.Id)
            {
                jokers.Add(tile);
            }
            else
            {
                normals.Add(tile);
            }
        }

        var ordered = new List<Tile>(sorted.Count);
        ordered.AddRange(jokers);
        ordered.AddRange(normals);
        if (drawnTile is { } tail)
        {
            ordered.Add(tail);
        }

        return ordered;
    }

    private static IReadOnlyList<TileView> ProjectMelds(PlayerState player)
    {
        if (player.Melds.Count == 0)
        {
            return Array.Empty<TileView>();
        }

        // 一项代表一个副露：Label 是「种类缩写 + 每张牌标签」的完整展示文本（契约 §3.3）。
        var melds = new TileView[player.Melds.Count];
        for (int index = 0; index < player.Melds.Count; index++)
        {
            Meld meld = player.Melds[index];
            var text = new StringBuilder(MeldAbbreviation(meld.Kind));
            for (int tileIndex = 0; tileIndex < meld.Tiles.Count; tileIndex++)
            {
                text.Append(' ').Append(Label(meld.Tiles[tileIndex].Type));
            }

            melds[index] = new TileView(meld.Tiles[0].Id, text.ToString(), false, meld.Tiles[0].Type);
        }

        return melds;
    }

    internal static IReadOnlyList<MeldGroupView> ProjectMeldGroups(
        PlayerState player,
        TileType? jokerType,
        byte viewerSeat = PanoramaSeat,
        Tile? pendingSupplementTile = null)
    {
        if (player.Melds.Count == 0)
        {
            return Array.Empty<MeldGroupView>();
        }

        bool panorama = viewerSeat == PanoramaSeat;
        bool pendingUpgraded = false;
        var groups = new MeldGroupView[player.Melds.Count];
        for (int index = 0; index < player.Melds.Count; index++)
        {
            Meld meld = player.Melds[index];
            bool upgradePending = !pendingUpgraded
                && pendingSupplementTile is { IsUnknown: false } fourth
                && meld.Kind == MeldKind.Pong
                && meld.Tiles.Count == 3
                && meld.Tiles[0].Type.Id == fourth.Type.Id;

            if (upgradePending && pendingSupplementTile is { } fourthTile)
            {
                pendingUpgraded = true;
                var tiles = new TileView[4];
                for (int tileIndex = 0; tileIndex < 3; tileIndex++)
                {
                    Tile tile = meld.Tiles[tileIndex];
                    tiles[tileIndex] = new TileView(
                        tile.Id,
                        Label(tile.Type),
                        IsJoker(tile, jokerType),
                        tile.Type,
                        IsBack: false);
                }

                tiles[3] = new TileView(
                    fourthTile.Id,
                    Label(fourthTile.Type),
                    IsJoker(fourthTile, jokerType),
                    fourthTile.Type,
                    IsBack: false,
                    IsWinning: true);
                groups[index] = new MeldGroupView(MeldKind.KongSupplement, tiles, Meld.NoTargetSeat);
                continue;
            }

            var standardTiles = new TileView[meld.Tiles.Count];
            for (int tileIndex = 0; tileIndex < meld.Tiles.Count; tileIndex++)
            {
                Tile tile = meld.Tiles[tileIndex];
                bool isBack = meld.Kind == MeldKind.KongConcealed && tileIndex is 1 or 2;
                standardTiles[tileIndex] = new TileView(
                    tile.Id,
                    Label(tile.Type),
                    IsJoker(tile, jokerType),
                    tile.Type,
                    IsBack: isBack);
            }

            byte targetRelativeSeat = Meld.NoTargetSeat;
            if (meld.Kind is MeldKind.Pong or MeldKind.KongExposed
                && meld.TargetSeat < GameState.PlayerCount
                && meld.TargetSeat != player.Seat)
            {
                targetRelativeSeat = panorama
                    ? meld.TargetSeat
                    : (byte)((meld.TargetSeat - viewerSeat + GameState.PlayerCount) % GameState.PlayerCount);
            }

            groups[index] = new MeldGroupView(meld.Kind, standardTiles, targetRelativeSeat);
        }

        return groups;
    }

    private static IReadOnlyList<TileView> ProjectDiscardsWithExtra(PlayerState player, TileType? jokerType, Tile extraTile)
    {
        int count = player.Discards.Count;
        var discards = new TileView[count + 1];
        for (int index = 0; index < count; index++)
        {
            Tile tile = player.Discards.Items[index];
            discards[index] = new TileView(tile.Id, Label(tile.Type), IsJoker(tile, jokerType), tile.Type);
        }

        discards[count] = new TileView(extraTile.Id, Label(extraTile.Type), IsJoker(extraTile, jokerType), extraTile.Type);
        return discards;
    }

    private static IReadOnlyList<TileView> ProjectDiscards(PlayerState player, TileType? jokerType)
    {
        if (player.Discards.Count == 0)
        {
            return Array.Empty<TileView>();
        }

        var discards = new TileView[player.Discards.Count];
        for (int index = 0; index < player.Discards.Count; index++)
        {
            Tile tile = player.Discards.Items[index];
            discards[index] = new TileView(tile.Id, Label(tile.Type), IsJoker(tile, jokerType), tile.Type);
        }

        return discards;
    }

    private static CommandVerb VerbAt(int index) => index switch
    {
        0 => CommandVerb.Discard,
        1 => CommandVerb.Pong,
        2 => CommandVerb.Kong,
        3 => CommandVerb.Win,
        _ => CommandVerb.Pass,
    };

    private static bool IsJokerActive(TileType joker) =>
        joker.Id < MatchRules.TotalTileTypeCount
        && (byte)joker.Suit is >= (byte)SuitType.Character and <= (byte)SuitType.Dragon;

    private static bool IsJoker(Tile tile, TileType? jokerType) =>
        jokerType is { } jt && IsJokerActive(jt) && tile.Type.Id == jt.Id;
}
