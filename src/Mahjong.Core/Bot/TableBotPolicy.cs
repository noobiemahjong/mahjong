using Mahjong.Core.Content.Tables;
using Mahjong.Core.Rules;

namespace Mahjong.Core.Bot;

/// <summary>
/// 基于 <c>ai_dictionary_*</c> 牌效表、听牌检测与公共可见剩余张数估算的确定性 Bot 策略。
/// 自己回合按 七对自摸 → 普通自摸 → 有益暗杠/补杠 → 最优牌效出牌 决策；
/// 弃牌响应窗口按 有益明杠 → 有益碰 → 过 决策。
/// 只读局面，不偷看牌墙与他家暗牌，不读时钟、不 sleep、不做 IO、不消费 <see cref="BotContext.Random"/>。
/// </summary>
public sealed class TableBotPolicy : IBotPolicy
{
    private const int TileTypeCount = 34;
    private const int MaxCopiesPerType = 4;
    private const int SuitGroupCount = 5;
    private const int ReadyHandSize = 13;

    private const double LiveTenpaiBaseScore = 100.0;
    private const double LiveWaitCopyWeight = 10.0;
    private const double LiveWaitTypeWeight = 0.5;
    private const double DeadTenpaiBonus = 0.01;
    private const double SevenPairsNearBonus = 0.5;
    private const double SingleJokerNoPairPenalty = 0.1;
    private const double KongTolerance = 0.15;
    private const double PongMinGain = 0.001;
    private const double ScoreTieEpsilon = 1e-12;

    private readonly TableCatalog _tables;
    private readonly IWinChecker _wins;
    private readonly ICardAndSkillVerifier _staticVerifier;
    private readonly Func<ICardAndSkillVerifier>? _verifierProvider;
    private readonly Func<ushort, bool>? _isTileTypeInPool;
    private readonly TileType _staticJoker;

    private ICardAndSkillVerifier ActiveVerifier => _verifierProvider?.Invoke() ?? _staticVerifier;

    private TileType ActiveJoker => _verifierProvider is not null ? ActiveVerifier.Joker : _staticJoker;

    private bool ActiveJokerActive => IsJokerActive(ActiveJoker);

    /// <summary>创建牌效查表 Bot 策略。</summary>
    /// <param name="tables">已加载的查表目录（含 <c>ai_dictionary_*</c>）。</param>
    /// <param name="wins">胡牌判定器（用于听牌检测）。</param>
    /// <param name="verifier">动作二次校验器；每个非「过」动作在返回前都经它校验一次。</param>
    /// <param name="joker">当前局鬼牌牌种；<c>default(TileType)</c> 表示本局无鬼。</param>
    /// <param name="verifierProvider">可选动态校验器提供器（翻鬼模式下每局返回最新校验器与鬼牌）。</param>
    /// <param name="isTileTypeInPool">可选牌池过滤谓词；不在当前牌池内的牌种按已见满 4 张且不计入听牌。</param>
    /// <exception cref="ArgumentNullException"><paramref name="tables"/>、<paramref name="wins"/> 或 <paramref name="verifier"/> 为 null。</exception>
    public TableBotPolicy(
        TableCatalog tables,
        IWinChecker wins,
        ICardAndSkillVerifier verifier,
        TileType joker = default,
        Func<ICardAndSkillVerifier>? verifierProvider = null,
        Func<ushort, bool>? isTileTypeInPool = null)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(wins);
        ArgumentNullException.ThrowIfNull(verifier);

        _tables = tables;
        _wins = wins;
        _staticVerifier = verifier;
        _verifierProvider = verifierProvider;
        _isTileTypeInPool = isTileTypeInPool;
        _staticJoker = joker;
    }

    /// <inheritdoc />
    public BotDecision Decide(BotContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        GameState state = context.State;
        PlayerState self = context.Self;
        ICardAndSkillVerifier verifier = ActiveVerifier;

        Span<byte> visibleCounts = stackalloc byte[TileTypeCount];
        CountVisibleTiles(state, self, visibleCounts, _isTileTypeInPool);

        if (state.CurrentSeat == self.Seat)
        {
            if (HasSkill(context, SkillId.SelfDrawnWith13Orphans)
                && verifier.Verify(state, self, SkillId.SelfDrawnWith13Orphans, null, null))
            {
                return new BotDecision(SkillId.SelfDrawnWith13Orphans, null);
            }

            if (HasSkill(context, SkillId.SelfDrawnWith7Pairs)
                && verifier.Verify(state, self, SkillId.SelfDrawnWith7Pairs, null, null))
            {
                return new BotDecision(SkillId.SelfDrawnWith7Pairs, null);
            }

            if (HasSkill(context, SkillId.SelfDrawn)
                && verifier.Verify(state, self, SkillId.SelfDrawn, null, null))
            {
                return new BotDecision(SkillId.SelfDrawn, null);
            }

            return DecideTurnDiscardOrKong(context, visibleCounts);
        }

        if (context.TargetCard is Tile targetCard)
        {
            return DecideResponse(context, targetCard, visibleCounts);
        }

        throw new InvalidOperationException(
            "TableBotPolicy cannot decide: it is not the self player's turn and there is no target card to respond to.");
    }

    private BotDecision DecideTurnDiscardOrKong(BotContext context, ReadOnlySpan<byte> visibleCounts)
    {
        GameState state = context.State;
        PlayerState self = context.Self;
        IReadOnlyList<Tile> hand = context.Hand;
        IReadOnlyList<Meld> melds = self.Melds;

        Span<bool> triedTypes = stackalloc bool[TileTypeCount];
        List<Tile> buffer = new(hand.Count);
        double bestDiscardScore = double.NegativeInfinity;
        Tile? bestDiscardTile = null;

        for (int slot = 0; slot < hand.Count; slot++)
        {
            Tile tile = hand[slot];
            ushort typeId = tile.Type.Id;
            if (typeId < TileTypeCount && triedTypes[typeId])
            {
                continue;
            }

            if (!ActiveVerifier.Verify(state, self, null, tile, null))
            {
                continue;
            }

            if (typeId < TileTypeCount)
            {
                triedTypes[typeId] = true;
            }

            buffer.Clear();
            for (int other = 0; other < hand.Count; other++)
            {
                if (other != slot)
                {
                    buffer.Add(hand[other]);
                }
            }

            double score = Evaluate13TileHand(buffer, melds, visibleCounts);
            if (!bestDiscardTile.HasValue || score > bestDiscardScore + ScoreTieEpsilon)
            {
                bestDiscardScore = score;
                bestDiscardTile = tile;
            }
        }

        if (!bestDiscardTile.HasValue)
        {
            throw new InvalidOperationException(
                "TableBotPolicy cannot decide: the hand contains no legal discard tile.");
        }

        if (HasSkill(context, SkillId.Kong)
            && !state.IsWallEmpty
            && ActiveVerifier.Verify(state, self, SkillId.Kong, null, null))
        {
            if (TryEvaluateSelfKong(hand, melds, visibleCounts, buffer, out double afterKongScore)
                && ShouldAcceptKong(bestDiscardScore, afterKongScore))
            {
                return new BotDecision(SkillId.Kong, null);
            }
        }

        return new BotDecision(null, bestDiscardTile);
    }

    private BotDecision DecideResponse(BotContext context, Tile targetCard, ReadOnlySpan<byte> visibleCounts)
    {
        GameState state = context.State;
        PlayerState self = context.Self;
        IReadOnlyList<Tile> hand = context.Hand;
        IReadOnlyList<Meld> melds = self.Melds;

        bool canKong = HasSkill(context, SkillId.Kong)
            && !state.IsWallEmpty
            && ActiveVerifier.Verify(state, self, SkillId.Kong, null, targetCard);
        bool canPong = HasSkill(context, SkillId.Pong)
            && ActiveVerifier.Verify(state, self, SkillId.Pong, null, targetCard);

        if (!canKong && !canPong)
        {
            return default;
        }

        double currentScore = Evaluate13TileHand(hand, melds, visibleCounts);

        if (canKong)
        {
            List<Tile> afterKongHand = new(Math.Max(0, hand.Count - 3));
            List<Tile> kongTiles = new(4) { targetCard };
            int removed = 0;
            for (int index = 0; index < hand.Count; index++)
            {
                Tile tile = hand[index];
                if (removed < 3 && tile.Type.Id == targetCard.Type.Id)
                {
                    kongTiles.Add(tile);
                    removed++;
                }
                else
                {
                    afterKongHand.Add(tile);
                }
            }

            if (removed == 3)
            {
                List<Meld> simMelds = new(melds.Count + 1);
                for (int index = 0; index < melds.Count; index++)
                {
                    simMelds.Add(melds[index]);
                }

                simMelds.Add(new Meld(MeldKind.KongExposed, kongTiles, opened: true, targetSeat: Meld.NoTargetSeat));
                double afterKongScore = Evaluate13TileHand(afterKongHand, simMelds, visibleCounts);
                if (ShouldAcceptKong(currentScore, afterKongScore))
                {
                    return new BotDecision(SkillId.Kong, null);
                }
            }
        }

        if (canPong)
        {
            List<Tile> afterPongHand = new(Math.Max(0, hand.Count - 2));
            List<Tile> pongTiles = new(3) { targetCard };
            int removed = 0;
            for (int index = 0; index < hand.Count; index++)
            {
                Tile tile = hand[index];
                if (removed < 2 && tile.Type.Id == targetCard.Type.Id)
                {
                    pongTiles.Add(tile);
                    removed++;
                }
                else
                {
                    afterPongHand.Add(tile);
                }
            }

            if (removed == 2)
            {
                List<Meld> simMelds = new(melds.Count + 1);
                for (int index = 0; index < melds.Count; index++)
                {
                    simMelds.Add(melds[index]);
                }

                simMelds.Add(new Meld(MeldKind.Pong, pongTiles, opened: true, targetSeat: Meld.NoTargetSeat));

                double bestAfterPongScore = EvaluateBestDiscardAfterPong(afterPongHand, simMelds, visibleCounts);
                if (bestAfterPongScore > currentScore + PongMinGain)
                {
                    return new BotDecision(SkillId.Pong, null);
                }
            }
        }

        return default;
    }

    private double EvaluateBestDiscardAfterPong(
        List<Tile> afterPongHand,
        IReadOnlyList<Meld> simMelds,
        ReadOnlySpan<byte> visibleCounts)
    {
        Span<bool> triedTypes = stackalloc bool[TileTypeCount];
        List<Tile> buffer = new(Math.Max(0, afterPongHand.Count - 1));
        double bestScore = double.NegativeInfinity;
        bool found = false;

        for (int slot = 0; slot < afterPongHand.Count; slot++)
        {
            Tile tile = afterPongHand[slot];
            if (IsJokerTile(tile))
            {
                continue;
            }

            ushort typeId = tile.Type.Id;
            if (typeId < TileTypeCount)
            {
                if (triedTypes[typeId])
                {
                    continue;
                }

                triedTypes[typeId] = true;
            }

            buffer.Clear();
            for (int other = 0; other < afterPongHand.Count; other++)
            {
                if (other != slot)
                {
                    buffer.Add(afterPongHand[other]);
                }
            }

            double score = Evaluate13TileHand(buffer, simMelds, visibleCounts);
            if (!found || score > bestScore + ScoreTieEpsilon)
            {
                bestScore = score;
                found = true;
            }
        }

        return found ? bestScore : double.NegativeInfinity;
    }

    private bool TryEvaluateSelfKong(
        IReadOnlyList<Tile> hand,
        IReadOnlyList<Meld> melds,
        ReadOnlySpan<byte> visibleCounts,
        List<Tile> buffer,
        out double afterKongScore)
    {
        // 与 KongSkill.TryResolve 顺序一致：先补杠，再暗杠，排除鬼牌。
        for (int slot = 0; slot < hand.Count; slot++)
        {
            Tile tile = hand[slot];
            if (IsJokerTile(tile) || tile.IsUnknown)
            {
                continue;
            }

            int pongIndex = FindPongMeldIndex(melds, tile.Type.Id);
            if (pongIndex < 0)
            {
                continue;
            }

            buffer.Clear();
            for (int other = 0; other < hand.Count; other++)
            {
                if (other != slot)
                {
                    buffer.Add(hand[other]);
                }
            }

            Meld existingPong = melds[pongIndex];
            List<Tile> upgradedTiles = new(4)
            {
                existingPong.Tiles[0],
                existingPong.Tiles[1],
                existingPong.Tiles[2],
                tile,
            };
            List<Meld> simMelds = new(melds.Count);
            for (int i = 0; i < melds.Count; i++)
            {
                simMelds.Add(i == pongIndex
                    ? new Meld(MeldKind.KongSupplement, upgradedTiles, existingPong.Opened, existingPong.TargetSeat)
                    : melds[i]);
            }

            afterKongScore = Evaluate13TileHand(buffer, simMelds, visibleCounts);
            return true;
        }

        Span<byte> counts = stackalloc byte[TileTypeCount];
        for (int slot = 0; slot < hand.Count; slot++)
        {
            Tile tile = hand[slot];
            if (IsJokerTile(tile) || tile.IsUnknown || tile.Type.Id >= TileTypeCount)
            {
                continue;
            }

            counts[tile.Type.Id]++;
            if (counts[tile.Type.Id] != 4)
            {
                continue;
            }

            ushort targetTypeId = tile.Type.Id;
            buffer.Clear();
            List<Tile> concealedTiles = new(4);
            for (int other = 0; other < hand.Count; other++)
            {
                Tile candidate = hand[other];
                if (candidate.Type.Id == targetTypeId)
                {
                    concealedTiles.Add(candidate);
                }
                else
                {
                    buffer.Add(candidate);
                }
            }

            List<Meld> simMelds = new(melds.Count + 1);
            for (int i = 0; i < melds.Count; i++)
            {
                simMelds.Add(melds[i]);
            }

            simMelds.Add(new Meld(MeldKind.KongConcealed, concealedTiles, opened: false, targetSeat: Meld.NoTargetSeat));
            afterKongScore = Evaluate13TileHand(buffer, simMelds, visibleCounts);
            return true;
        }

        afterKongScore = double.NegativeInfinity;
        return false;
    }

    private static bool ShouldAcceptKong(double baselineScore, double afterKongScore)
    {
        if (baselineScore >= LiveTenpaiBaseScore && afterKongScore < LiveTenpaiBaseScore)
        {
            return false;
        }

        return afterKongScore >= baselineScore - KongTolerance;
    }

    private double Evaluate13TileHand(
        IReadOnlyList<Tile> hand,
        IReadOnlyList<Meld> melds,
        ReadOnlySpan<byte> visibleCounts)
    {
        Span<byte> rankCounts = stackalloc byte[TileTypeCount];
        Span<ulong> suitKeys = stackalloc ulong[SuitGroupCount];
        Span<bool> suitPresent = stackalloc bool[SuitGroupCount];
        double tableScore = ComputeTableEfficiencyScore(
            hand,
            melds.Count,
            rankCounts,
            suitKeys,
            suitPresent,
            out int jokerCount,
            out int oddCount);

        bool mayWinRegular = CanPossiblyWinRegularWithOneMoreTile(suitKeys, suitPresent, jokerCount);
        bool mayWinSevenPairs = melds.Count == 0 && hand.Count == ReadyHandSize && oddCount <= jokerCount + 1;
        bool mayWinThirteenOrphans = melds.Count == 0 && hand.Count == ReadyHandSize;

        if (!mayWinRegular && !mayWinSevenPairs && !mayWinThirteenOrphans)
        {
            return tableScore;
        }

        Span<bool> seenWaits = stackalloc bool[TileTypeCount];
        int waitTypeCount = 0;
        int liveWaitCopies = 0;

        TileType joker = ActiveJoker;
        if (mayWinRegular)
        {
            IReadOnlyList<TileType> regularWaits = _wins.GetWinningTypes(hand, melds, joker);
            for (int index = 0; index < regularWaits.Count; index++)
            {
                ushort id = regularWaits[index].Id;
                if (id < TileTypeCount && !seenWaits[id] && (_isTileTypeInPool is null || _isTileTypeInPool(id)))
                {
                    seenWaits[id] = true;
                    waitTypeCount++;
                    liveWaitCopies += Math.Clamp(MaxCopiesPerType - visibleCounts[id], 0, MaxCopiesPerType);
                }
            }
        }

        if (mayWinSevenPairs)
        {
            IReadOnlyList<TileType> sevenPairWaits = _wins.GetSevenPairsWinningTypes(hand, joker);
            for (int index = 0; index < sevenPairWaits.Count; index++)
            {
                ushort id = sevenPairWaits[index].Id;
                if (id < TileTypeCount && !seenWaits[id] && (_isTileTypeInPool is null || _isTileTypeInPool(id)))
                {
                    seenWaits[id] = true;
                    waitTypeCount++;
                    liveWaitCopies += Math.Clamp(MaxCopiesPerType - visibleCounts[id], 0, MaxCopiesPerType);
                }
            }
        }

        if (mayWinThirteenOrphans)
        {
            IReadOnlyList<TileType> orphanWaits = _wins.GetThirteenOrphansWinningTypes(hand, joker);
            for (int index = 0; index < orphanWaits.Count; index++)
            {
                ushort id = orphanWaits[index].Id;
                if (id < TileTypeCount && !seenWaits[id] && (_isTileTypeInPool is null || _isTileTypeInPool(id)))
                {
                    seenWaits[id] = true;
                    waitTypeCount++;
                    liveWaitCopies += Math.Clamp(MaxCopiesPerType - visibleCounts[id], 0, MaxCopiesPerType);
                }
            }
        }

        if (liveWaitCopies > 0)
        {
            return LiveTenpaiBaseScore
                + (liveWaitCopies * LiveWaitCopyWeight)
                + (waitTypeCount * LiveWaitTypeWeight)
                + tableScore;
        }

        if (waitTypeCount > 0)
        {
            return tableScore + DeadTenpaiBonus;
        }

        return tableScore;
    }

    /// <summary>
    /// 零假阴性剪枝：判断 13 张折算手牌在摸入任意 1 张牌（鬼牌或某花色非鬼牌）后是否还有可能满足常规胡。
    /// 若不可行则跳过昂贵的 <see cref="IWinChecker.GetWinningTypes"/> 34 牌种枚举。
    /// </summary>
    private bool CanPossiblyWinRegularWithOneMoreTile(
        ReadOnlySpan<ulong> suitKeys,
        ReadOnlySpan<bool> suitPresent,
        int jokerCount)
    {
        int impossibleCount = 0;
        int sumMinJoker = 0;
        int maxMinJoker = 0;

        for (int group = 0; group < SuitGroupCount; group++)
        {
            if (!suitPresent[group])
            {
                continue;
            }

            if (!_tables.TryGetWinRows(SuitOf(group), suitKeys[group], out IReadOnlyList<WinRow> rows))
            {
                impossibleCount++;
                if (impossibleCount >= 2)
                {
                    return false;
                }

                continue;
            }

            int minJoker = int.MaxValue;
            for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            {
                WinRow row = rows[rowIndex];
                if (row.HasWin && row.NeedJoker < minJoker)
                {
                    minJoker = row.NeedJoker;
                }
            }

            if (minJoker == int.MaxValue)
            {
                impossibleCount++;
                if (impossibleCount >= 2)
                {
                    return false;
                }

                continue;
            }

            sumMinJoker += minJoker;
            if (minJoker > maxMinJoker)
            {
                maxMinJoker = minJoker;
            }
        }

        if (impossibleCount == 1)
        {
            return sumMinJoker <= jokerCount;
        }

        // 无不可行花色：要么加鬼牌（可用鬼牌 +1），要么加某花色非鬼牌（最多改善 1 个花色）。
        return sumMinJoker <= jokerCount + 1 || (sumMinJoker - maxMinJoker) <= jokerCount;
    }

    private double ComputeTableEfficiencyScore(
        IReadOnlyList<Tile> hand,
        int meldCount,
        Span<byte> rankCounts,
        Span<ulong> suitKeys,
        Span<bool> suitPresent,
        out int jokerCount,
        out int oddCount)
    {
        jokerCount = 0;

        for (int index = 0; index < hand.Count; index++)
        {
            Tile tile = hand[index];
            if (IsJokerTile(tile))
            {
                jokerCount++;
                continue;
            }

            ushort id = tile.Type.Id;
            if (id < TileTypeCount && rankCounts[id] < MaxCopiesPerType)
            {
                rankCounts[id]++;
            }
        }

        double noPair = 0.0;
        double hasPair = double.NegativeInfinity;

        for (int group = 0; group < SuitGroupCount; group++)
        {
            (int offset, int length) = GroupRange(group);
            ReadOnlySpan<byte> ranks = rankCounts.Slice(offset, length);

            bool hasAnyTile = false;
            for (int r = 0; r < ranks.Length; r++)
            {
                if (ranks[r] != 0)
                {
                    hasAnyTile = true;
                    break;
                }
            }

            suitPresent[group] = hasAnyTile;
            ulong key = hasAnyTile ? TableKey.Encode(ranks) : 0UL;
            suitKeys[group] = key;

            double bestNoPair = 0.0;
            double bestWithPair = double.NegativeInfinity;
            bool hasNoPairRow = false;
            bool hasWithPairRow = false;

            if (_tables.TryGetAiRows(SuitOf(group), key, out IReadOnlyList<AiRow> rows))
            {
                for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
                {
                    AiRow row = rows[rowIndex];
                    if (row.HasPair)
                    {
                        if (!hasWithPairRow || row.Probability > bestWithPair)
                        {
                            bestWithPair = row.Probability;
                            hasWithPairRow = true;
                        }
                    }
                    else
                    {
                        if (!hasNoPairRow || row.Probability > bestNoPair)
                        {
                            bestNoPair = row.Probability;
                            hasNoPairRow = true;
                        }
                    }
                }
            }

            double nextNoPair = noPair + bestNoPair;
            double nextHasPair = double.NegativeInfinity;
            if (double.IsFinite(hasPair))
            {
                nextHasPair = hasPair + bestNoPair;
            }

            if (hasWithPairRow)
            {
                double candidate = noPair + bestWithPair;
                if (candidate > nextHasPair)
                {
                    nextHasPair = candidate;
                }
            }

            noPair = nextNoPair;
            hasPair = nextHasPair;
        }

        double score = double.IsFinite(hasPair) ? hasPair : noPair;
        if (jokerCount >= 2)
        {
            score = Math.Max(score, noPair);
        }
        else if (jokerCount == 1)
        {
            score = Math.Max(score, noPair - SingleJokerNoPairPenalty);
        }

        oddCount = 0;
        for (int typeId = 0; typeId < TileTypeCount; typeId++)
        {
            oddCount += rankCounts[typeId] & 1;
        }

        if (meldCount == 0 && oddCount - jokerCount <= 3)
        {
            score += SevenPairsNearBonus;
        }

        return score;
    }

    private static void CountVisibleTiles(
        GameState state,
        PlayerState self,
        Span<byte> visibleCounts,
        Func<ushort, bool>? isTileTypeInPool)
    {
        if (isTileTypeInPool is not null)
        {
            for (ushort typeId = 0; typeId < TileTypeCount; typeId++)
            {
                if (!isTileTypeInPool(typeId))
                {
                    visibleCounts[typeId] = MaxCopiesPerType;
                }
            }
        }

        IReadOnlyList<Tile> selfHand = self.Hand.Items;
        for (int index = 0; index < selfHand.Count; index++)
        {
            AddVisible(visibleCounts, selfHand[index]);
        }

        IReadOnlyList<Tile> revealed = state.Revealed.Items;
        for (int index = 0; index < revealed.Count; index++)
        {
            AddVisible(visibleCounts, revealed[index]);
        }

        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            PlayerState player = state.Players[seat];

            IReadOnlyList<Meld> melds = player.Melds;
            for (int meldIndex = 0; meldIndex < melds.Count; meldIndex++)
            {
                IReadOnlyList<Tile> tiles = melds[meldIndex].Tiles;
                for (int tileIndex = 0; tileIndex < tiles.Count; tileIndex++)
                {
                    AddVisible(visibleCounts, tiles[tileIndex]);
                }
            }

            IReadOnlyList<Tile> discards = player.Discards.Items;
            for (int discardIndex = 0; discardIndex < discards.Count; discardIndex++)
            {
                AddVisible(visibleCounts, discards[discardIndex]);
            }
        }
    }

    private static void AddVisible(Span<byte> visibleCounts, Tile tile)
    {
        if (tile.IsUnknown)
        {
            return;
        }

        ushort id = tile.Type.Id;
        if (id < TileTypeCount && visibleCounts[id] < MaxCopiesPerType)
        {
            visibleCounts[id]++;
        }
    }

    private static int FindPongMeldIndex(IReadOnlyList<Meld> melds, ushort typeId)
    {
        for (int index = 0; index < melds.Count; index++)
        {
            Meld meld = melds[index];
            if (meld.Kind == MeldKind.Pong && meld.Tiles[0].Type.Id == typeId)
            {
                return index;
            }
        }

        return -1;
    }

    private static bool HasSkill(BotContext context, SkillId skill)
    {
        IReadOnlyList<SkillId> available = context.AvailableSkills;
        for (int index = 0; index < available.Count; index++)
        {
            if (available[index] == skill)
            {
                return true;
            }
        }

        return false;
    }

    private bool IsJokerTile(Tile tile)
    {
        TileType joker = ActiveJoker;
        return IsJokerActive(joker) && !tile.IsUnknown && tile.Type.Id == joker.Id;
    }

    private static bool IsJokerActive(TileType joker) =>
        joker.Id < TileTypeCount
        && (byte)joker.Suit is >= (byte)SuitType.Character and <= (byte)SuitType.Dragon;

    private static (int Offset, int Length) GroupRange(int group) => group switch
    {
        0 => (0, 9),
        1 => (9, 9),
        2 => (18, 9),
        3 => (27, 4),
        4 => (31, 3),
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };

    private static SuitType SuitOf(int group) => group switch
    {
        0 => SuitType.Character,
        1 => SuitType.Dot,
        2 => SuitType.Bamboo,
        3 => SuitType.Wind,
        4 => SuitType.Dragon,
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };
}
