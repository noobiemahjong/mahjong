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
    private const double HardOneShantenBaseScore = 15.0;
    private const double HardOneShantenLiveCopyWeight = 0.45;
    private const double HardThirteenOrphansOneShantenFloor = 18.0;
    private const double HardThirteenOrphansOneShantenLiveWeight = 0.3;
    private const double ThirteenOrphansTwoShantenBaseBonus = 0.35;
    private const double ThirteenOrphansTwoShantenLiveWeight = 0.015;
    private const double ThirteenOrphansTwoShantenMaxDpScore = 2.5;
    private const int ThirteenOrphansOneShantenMinWall = 12;
    private const int ThirteenOrphansTwoShantenMinWall = 50;
    private const int MaxSuitNeedJoker = 12;
    private const double NoJokerWaitEvMultiplier = 1.35;
    private const double SevenPairsWaitEvMultiplier = 1.45;
    private const double SevenPairsNoJokerWaitEvMultiplier = 2.0;
    private const double ThirteenOrphansWaitEvMultiplier = 4.0;
    private const double TwelveCardContractRiskPenalty = 0.35;
    private const int ExposedKongRiskStartWall = 20;
    private const double ExposedKongRiskBasePenalty = 0.03;
    private const double ExposedKongRiskMaxExtraPenalty = 0.03;
    private const int SupplementKongRiskStartWall = 22;
    private const double SupplementKongRiskExtraThreshold = 0.5;
    private const double FollowDiscardBonus = 0.03;
    private const double SingleJokerNoPairPenalty = 0.1;
    private const double KongTolerance = 0.15;
    private const double HardKongTolerance = 0.8;
    private const double PongMinGain = 0.001;
    private const double ScoreTieEpsilon = 1e-12;

    private readonly TableCatalog _tables;
    private readonly IWinChecker _wins;
    private readonly ICardAndSkillVerifier _staticVerifier;
    private readonly Func<ICardAndSkillVerifier>? _verifierProvider;
    private readonly Func<ushort, bool>? _isTileTypeInPool;
    private readonly TileType _staticJoker;

    /// <summary>当前策略难度档位。</summary>
    public BotDifficulty Difficulty { get; }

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
    /// <param name="difficulty">难度档位；默认 <see cref="BotDifficulty.Normal"/>。</param>
    /// <exception cref="ArgumentNullException"><paramref name="tables"/>、<paramref name="wins"/> 或 <paramref name="verifier"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="difficulty"/> 不是已定义的难度枚举值。</exception>
    public TableBotPolicy(
        TableCatalog tables,
        IWinChecker wins,
        ICardAndSkillVerifier verifier,
        TileType joker = default,
        Func<ICardAndSkillVerifier>? verifierProvider = null,
        Func<ushort, bool>? isTileTypeInPool = null,
        BotDifficulty difficulty = BotDifficulty.Normal)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(wins);
        ArgumentNullException.ThrowIfNull(verifier);
        if (difficulty is not (BotDifficulty.Easy or BotDifficulty.Normal or BotDifficulty.Hard))
        {
            throw new ArgumentOutOfRangeException(nameof(difficulty), difficulty, "Unsupported BotDifficulty value.");
        }

        _tables = tables;
        _wins = wins;
        _staticVerifier = verifier;
        _verifierProvider = verifierProvider;
        _isTileTypeInPool = isTileTypeInPool;
        _staticJoker = joker;
        Difficulty = difficulty;
    }

    /// <inheritdoc />
    public BotDecision Decide(BotContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        GameState state = context.State;
        PlayerState self = context.Self;
        ICardAndSkillVerifier verifier = ActiveVerifier;

        Span<byte> visibleCounts = stackalloc byte[TileTypeCount];
        if (Difficulty != BotDifficulty.Easy)
        {
            CountVisibleTiles(state, self, visibleCounts, _isTileTypeInPool);
        }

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

        if (Difficulty == BotDifficulty.Easy)
        {
            if (HasSkill(context, SkillId.Kong)
                && !state.IsWallEmpty
                && ActiveVerifier.Verify(state, self, SkillId.Kong, null, null))
            {
                return new BotDecision(SkillId.Kong, null);
            }

            return DecideEasyDiscard(state, self, hand);
        }

        bool isHard = Difficulty == BotDifficulty.Hard;
        bool hasThreeMeldOpponent = isHard && HasOpponentWithThreeMelds(state, self.Seat);
        ushort followTypeId = 0;
        bool canFollowDiscard = isHard && TryGetFollowDiscardTypeId(state, self, out followTypeId);

        Span<bool> triedTypes = stackalloc bool[TileTypeCount];
        List<Tile> buffer = new(hand.Count);
        double bestDiscardScore = double.NegativeInfinity;
        double bestRawDiscardScore = double.NegativeInfinity;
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

            double rawScore = Evaluate13TileHand(buffer, melds, visibleCounts, state.Wall.Count);
            double score = rawScore;
            if (isHard && rawScore < LiveTenpaiBaseScore && typeId < TileTypeCount)
            {
                score += ComputeHardDiscardAdjustment(
                    state,
                    self.Seat,
                    typeId,
                    visibleCounts,
                    hasThreeMeldOpponent,
                    canFollowDiscard,
                    followTypeId);
            }

            if (!bestDiscardTile.HasValue || score > bestDiscardScore + ScoreTieEpsilon)
            {
                bestDiscardScore = score;
                bestRawDiscardScore = rawScore;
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
            if (TryEvaluateSelfKong(
                    hand,
                    melds,
                    visibleCounts,
                    state.Wall.Count,
                    buffer,
                    out double afterKongScore,
                    out bool isSupplement,
                    out ushort kongTypeId)
                && ShouldAcceptSelfKong(bestRawDiscardScore, afterKongScore, isSupplement, kongTypeId, state.Wall.Count))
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

        if (Difficulty == BotDifficulty.Easy)
        {
            if (canKong)
            {
                return new BotDecision(SkillId.Kong, null);
            }

            // 防止碰后手牌全为鬼牌（校验器禁止打鬼牌且碰后不可直接自摸，会造成无合法弃牌死局）。
            if (canPong && HasNonJokerAfterPong(hand, targetCard))
            {
                return new BotDecision(SkillId.Pong, null);
            }

            return default;
        }

        bool isHard = Difficulty == BotDifficulty.Hard;
        double currentScore = Evaluate13TileHand(hand, melds, visibleCounts, state.Wall.Count);
        bool protectSpecialHand = isHard && ShouldProtectSpecialHandFromMeld(hand, melds, visibleCounts, state.Wall.Count);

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
                double afterKongScore = Evaluate13TileHand(afterKongHand, simMelds, visibleCounts, state.Wall.Count);
                if ((!protectSpecialHand || afterKongScore >= LiveTenpaiBaseScore)
                    && ShouldAcceptKong(currentScore, afterKongScore))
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

                double bestAfterPongScore = EvaluateBestDiscardAfterPong(afterPongHand, simMelds, visibleCounts, state.Wall.Count);
                if (protectSpecialHand)
                {
                    if (bestAfterPongScore >= LiveTenpaiBaseScore && bestAfterPongScore > currentScore + PongMinGain)
                    {
                        return new BotDecision(SkillId.Pong, null);
                    }
                }
                else if (bestAfterPongScore > currentScore + PongMinGain)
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
        ReadOnlySpan<byte> visibleCounts,
        int wallCount)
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

            double score = Evaluate13TileHand(buffer, simMelds, visibleCounts, wallCount);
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
        int wallCount,
        List<Tile> buffer,
        out double afterKongScore,
        out bool isSupplement,
        out ushort kongTypeId)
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

            afterKongScore = Evaluate13TileHand(buffer, simMelds, visibleCounts, wallCount);
            isSupplement = true;
            kongTypeId = tile.Type.Id;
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
            afterKongScore = Evaluate13TileHand(buffer, simMelds, visibleCounts, wallCount);
            isSupplement = false;
            kongTypeId = targetTypeId;
            return true;
        }

        afterKongScore = double.NegativeInfinity;
        isSupplement = false;
        kongTypeId = 0;
        return false;
    }

    private bool ShouldAcceptSelfKong(
        double baselineScore,
        double afterKongScore,
        bool isSupplement,
        ushort kongTypeId,
        int wallCount)
    {
        if (!ShouldAcceptKong(baselineScore, afterKongScore))
        {
            return false;
        }

        if (Difficulty == BotDifficulty.Hard && isSupplement && wallCount <= SupplementKongRiskStartWall)
        {
            // 补杠打出的第 4 张本身即可被抢杠（即使本座已集齐 4 张，他家仍可凑顺/将抢杠胡）。
            // 中后期已活听时避开补杠防包三家。
            if (baselineScore >= LiveTenpaiBaseScore)
            {
                return false;
            }

            if (IsMiddleSuitTile(kongTypeId) && afterKongScore < baselineScore + SupplementKongRiskExtraThreshold)
            {
                return false;
            }
        }

        return true;
    }

    private bool ShouldAcceptKong(double baselineScore, double afterKongScore)
    {
        if (baselineScore >= LiveTenpaiBaseScore && afterKongScore < LiveTenpaiBaseScore)
        {
            return false;
        }

        if (Difficulty == BotDifficulty.Hard)
        {
            // 不从 1 向听倒退回 2+ 向听；允许微幅容忍保留高收益明杠与杠花。
            if (baselineScore >= HardOneShantenBaseScore && afterKongScore < HardOneShantenBaseScore)
            {
                return false;
            }

            return afterKongScore >= baselineScore - HardKongTolerance;
        }

        return afterKongScore >= baselineScore - KongTolerance;
    }

    private double Evaluate13TileHand(
        IReadOnlyList<Tile> hand,
        IReadOnlyList<Meld> melds,
        ReadOnlySpan<byte> visibleCounts,
        int wallCount)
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
            return Difficulty == BotDifficulty.Hard
                ? ComputeHardNonTenpaiScore(rankCounts, suitKeys, suitPresent, visibleCounts, melds.Count, hand.Count, jokerCount, oddCount, wallCount, tableScore)
                : tableScore;
        }

        Span<bool> seenWaits = stackalloc bool[TileTypeCount];
        Span<double> waitEvMultiplier = stackalloc double[TileTypeCount];
        int waitTypeCount = 0;
        int liveWaitCopies = 0;

        TileType joker = ActiveJoker;
        bool jokerActive = IsJokerActive(joker);
        bool isHard = Difficulty == BotDifficulty.Hard;
        if (mayWinRegular)
        {
            IReadOnlyList<TileType> regularWaits = _wins.GetWinningTypes(hand, melds, joker);
            for (int index = 0; index < regularWaits.Count; index++)
            {
                ushort id = regularWaits[index].Id;
                if (id < TileTypeCount && (_isTileTypeInPool is null || _isTileTypeInPool(id)))
                {
                    if (!seenWaits[id])
                    {
                        seenWaits[id] = true;
                        waitTypeCount++;
                        liveWaitCopies += Math.Clamp(MaxCopiesPerType - visibleCounts[id], 0, MaxCopiesPerType);
                    }

                    bool noJokerWin = jokerCount == 0 && !(jokerActive && id == joker.Id);
                    double mult = noJokerWin ? NoJokerWaitEvMultiplier : 1.0;
                    if (waitEvMultiplier[id] < mult)
                    {
                        waitEvMultiplier[id] = mult;
                    }
                }
            }
        }

        if (mayWinSevenPairs)
        {
            IReadOnlyList<TileType> sevenPairWaits = _wins.GetSevenPairsWinningTypes(hand, joker);
            for (int index = 0; index < sevenPairWaits.Count; index++)
            {
                ushort id = sevenPairWaits[index].Id;
                if (id < TileTypeCount && (_isTileTypeInPool is null || _isTileTypeInPool(id)))
                {
                    if (!seenWaits[id])
                    {
                        seenWaits[id] = true;
                        waitTypeCount++;
                        liveWaitCopies += Math.Clamp(MaxCopiesPerType - visibleCounts[id], 0, MaxCopiesPerType);
                    }

                    bool noJokerWin = jokerCount == 0 && !(jokerActive && id == joker.Id);
                    double mult = noJokerWin ? SevenPairsNoJokerWaitEvMultiplier : SevenPairsWaitEvMultiplier;
                    if (waitEvMultiplier[id] < mult)
                    {
                        waitEvMultiplier[id] = mult;
                    }
                }
            }
        }

        if (mayWinThirteenOrphans)
        {
            IReadOnlyList<TileType> orphanWaits = _wins.GetThirteenOrphansWinningTypes(hand, joker);
            for (int index = 0; index < orphanWaits.Count; index++)
            {
                ushort id = orphanWaits[index].Id;
                if (id < TileTypeCount && (_isTileTypeInPool is null || _isTileTypeInPool(id)))
                {
                    if (!seenWaits[id])
                    {
                        seenWaits[id] = true;
                        waitTypeCount++;
                        liveWaitCopies += Math.Clamp(MaxCopiesPerType - visibleCounts[id], 0, MaxCopiesPerType);
                    }

                    if (waitEvMultiplier[id] < ThirteenOrphansWaitEvMultiplier)
                    {
                        waitEvMultiplier[id] = ThirteenOrphansWaitEvMultiplier;
                    }
                }
            }
        }

        if (liveWaitCopies > 0)
        {
            double weightedCopies = liveWaitCopies;
            if (isHard)
            {
                weightedCopies = 0.0;
                for (int id = 0; id < TileTypeCount; id++)
                {
                    if (seenWaits[id])
                    {
                        int copies = Math.Clamp(MaxCopiesPerType - visibleCounts[id], 0, MaxCopiesPerType);
                        weightedCopies += copies * waitEvMultiplier[id];
                    }
                }
            }

            return LiveTenpaiBaseScore
                + (weightedCopies * LiveWaitCopyWeight)
                + (waitTypeCount * LiveWaitTypeWeight)
                + tableScore;
        }

        if (waitTypeCount > 0)
        {
            return tableScore + DeadTenpaiBonus;
        }

        return isHard
            ? ComputeHardNonTenpaiScore(rankCounts, suitKeys, suitPresent, visibleCounts, melds.Count, hand.Count, jokerCount, oddCount, wallCount, tableScore)
            : tableScore;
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

        if (Difficulty != BotDifficulty.Easy && meldCount == 0 && oddCount - jokerCount <= 3)
        {
            score += SevenPairsNearBonus;
        }

        return score;
    }

    private double ComputeHardNonTenpaiScore(
        ReadOnlySpan<byte> rankCounts,
        ReadOnlySpan<ulong> suitKeys,
        ReadOnlySpan<bool> suitPresent,
        ReadOnlySpan<byte> visibleCounts,
        int meldCount,
        int handCount,
        int jokerCount,
        int oddCount,
        int wallCount,
        double tableScore)
    {
        int live1ShantenCopies = ComputeExactOneShantenLiveCopies(
            rankCounts,
            suitKeys,
            suitPresent,
            visibleCounts,
            meldCount,
            handCount,
            jokerCount,
            oddCount);

        double score = live1ShantenCopies > 0
            ? HardOneShantenBaseScore + (live1ShantenCopies * HardOneShantenLiveCopyWeight) + tableScore
            : tableScore;

        if (meldCount == 0 && handCount == ReadyHandSize)
        {
            int shanten13 = EvaluateThirteenOrphansShaping(
                rankCounts,
                visibleCounts,
                jokerCount,
                wallCount,
                out int liveMissingCopies);
            if (shanten13 == 1)
            {
                score = Math.Max(score, HardThirteenOrphansOneShantenFloor + (liveMissingCopies * HardThirteenOrphansOneShantenLiveWeight));
            }
            else if (shanten13 == 2 && live1ShantenCopies == 0 && tableScore < ThirteenOrphansTwoShantenMaxDpScore)
            {
                score += ThirteenOrphansTwoShantenBaseBonus + (liveMissingCopies * ThirteenOrphansTwoShantenLiveWeight);
            }
        }

        return score;
    }

    private void LookupMinWinJokers(SuitType suit, ulong key, out int minNoPair, out int minWithPair)
    {
        if (key == 0UL)
        {
            minNoPair = 0;
            minWithPair = 2;
            return;
        }

        minNoPair = MaxSuitNeedJoker;
        minWithPair = MaxSuitNeedJoker;
        if (_tables.TryGetWinRows(suit, key, out IReadOnlyList<WinRow> rows))
        {
            for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            {
                WinRow row = rows[rowIndex];
                if (!row.HasWin)
                {
                    continue;
                }

                if (row.HasPair)
                {
                    if (row.NeedJoker < minWithPair)
                    {
                        minWithPair = row.NeedJoker;
                    }
                }
                else
                {
                    if (row.NeedJoker < minNoPair)
                    {
                        minNoPair = row.NeedJoker;
                    }
                }
            }
        }
    }

    private static int MinWinJokersFromArrays(ReadOnlySpan<int> noPair, ReadOnlySpan<int> withPair)
    {
        int sumNoPair = 0;
        for (int g = 0; g < SuitGroupCount; g++)
        {
            sumNoPair += noPair[g];
        }

        int best = sumNoPair + 2;
        for (int g = 0; g < SuitGroupCount; g++)
        {
            int cand = sumNoPair - noPair[g] + withPair[g];
            if (cand < best)
            {
                best = cand;
            }
        }

        return best;
    }

    private static int MinWinJokersWithOverrides(
        int baseSumNoPair,
        ReadOnlySpan<int> baseNoPair,
        ReadOnlySpan<int> baseWithPair,
        int g1,
        int g1No,
        int g1With,
        int g2 = -1,
        int g2No = 0,
        int g2With = 0)
    {
        int sumNo = baseSumNoPair - baseNoPair[g1] + g1No;
        if (g2 >= 0)
        {
            sumNo = sumNo - baseNoPair[g2] + g2No;
        }

        int best = sumNo + 2;
        for (int g = 0; g < SuitGroupCount; g++)
        {
            int no = g == g1 ? g1No : (g == g2 ? g2No : baseNoPair[g]);
            int with = g == g1 ? g1With : (g == g2 ? g2With : baseWithPair[g]);
            int cand = sumNo - no + with;
            if (cand < best)
            {
                best = cand;
            }
        }

        return best;
    }

    private int ComputeExactOneShantenLiveCopies(
        ReadOnlySpan<byte> rankCounts,
        ReadOnlySpan<ulong> suitKeys,
        ReadOnlySpan<bool> suitPresent,
        ReadOnlySpan<byte> visibleCounts,
        int meldCount,
        int handCount,
        int jokerCount,
        int oddCount)
    {
        bool sevenPairsOneShanten = meldCount == 0 && handCount == ReadyHandSize && (oddCount - jokerCount) == 3;

        Span<int> baseNoPair = stackalloc int[SuitGroupCount];
        Span<int> baseWithPair = stackalloc int[SuitGroupCount];
        int baseSumNoPair = 0;
        for (int g = 0; g < SuitGroupCount; g++)
        {
            LookupMinWinJokers(SuitOf(g), suitKeys[g], out int no, out int with);
            baseNoPair[g] = no;
            baseWithPair[g] = with;
            baseSumNoPair += no;
        }

        int baseMinJokers = MinWinJokersFromArrays(baseNoPair, baseWithPair);
        bool mayBeRegularOneShanten = baseMinJokers <= jokerCount + 5;
        if (!mayBeRegularOneShanten && !sevenPairsOneShanten)
        {
            return 0;
        }

        Span<bool> seen = stackalloc bool[TileTypeCount];
        TileType joker = ActiveJoker;
        bool jokerActive = IsJokerActive(joker);

        if (mayBeRegularOneShanten)
        {
            Span<int> discNoPair = stackalloc int[SuitGroupCount];
            Span<int> discWithPair = stackalloc int[SuitGroupCount];
            Span<byte> tempRanks = stackalloc byte[9];

            for (int g = 0; g < SuitGroupCount; g++)
            {
                if (!suitPresent[g])
                {
                    discNoPair[g] = MaxSuitNeedJoker;
                    discWithPair[g] = MaxSuitNeedJoker;
                    continue;
                }

                (int offset, int length) = GroupRange(g);
                ReadOnlySpan<byte> origRanks = rankCounts.Slice(offset, length);
                origRanks.CopyTo(tempRanks);
                SuitType suit = SuitOf(g);

                int bestDiscNo = MaxSuitNeedJoker;
                int bestDiscWith = MaxSuitNeedJoker;
                for (int r = 0; r < length; r++)
                {
                    if (origRanks[r] == 0)
                    {
                        continue;
                    }

                    tempRanks[r] = (byte)(origRanks[r] - 1);
                    ulong key = TableKey.Encode(tempRanks.Slice(0, length));
                    tempRanks[r] = origRanks[r];
                    LookupMinWinJokers(suit, key, out int no, out int with);
                    if (no < bestDiscNo) bestDiscNo = no;
                    if (with < bestDiscWith) bestDiscWith = with;
                }

                discNoPair[g] = bestDiscNo;
                discWithPair[g] = bestDiscWith;
            }

            // 摸入鬼牌：存在某弃牌使 minJokersToWin(S - d) <= jokerCount + 2 即为进张。
            if (jokerActive && visibleCounts[joker.Id] < MaxCopiesPerType)
            {
                for (int g2 = 0; g2 < SuitGroupCount; g2++)
                {
                    if (!suitPresent[g2])
                    {
                        continue;
                    }

                    int minAfter = MinWinJokersWithOverrides(
                        baseSumNoPair,
                        baseNoPair,
                        baseWithPair,
                        g2,
                        discNoPair[g2],
                        discWithPair[g2]);
                    if (minAfter <= jokerCount + 2)
                    {
                        seen[joker.Id] = true;
                        break;
                    }
                }
            }

            // 摸入非鬼牌（按含牌花色枚举相关候选）。
            int regularTarget = jokerCount + 1;
            for (int g1 = 0; g1 < SuitGroupCount; g1++)
            {
                if (!suitPresent[g1])
                {
                    continue;
                }

                (int offset, int length) = GroupRange(g1);
                ReadOnlySpan<byte> origRanks = rankCounts.Slice(offset, length);
                origRanks.CopyTo(tempRanks);
                SuitType suit = SuitOf(g1);
                bool isNumberSuit = g1 < 3;
                int otherSumNoPair = baseSumNoPair - baseNoPair[g1];

                for (int r = 0; r < length; r++)
                {
                    if (origRanks[r] >= MaxCopiesPerType)
                    {
                        continue;
                    }

                    int typeId = offset + r;
                    if (seen[typeId] || (jokerActive && typeId == joker.Id))
                    {
                        continue;
                    }

                    if (visibleCounts[typeId] >= MaxCopiesPerType)
                    {
                        continue;
                    }

                    if (isNumberSuit)
                    {
                        bool near = false;
                        int lo = Math.Max(0, r - 2);
                        int hi = Math.Min(length - 1, r + 2);
                        for (int k = lo; k <= hi; k++)
                        {
                            if (origRanks[k] > 0)
                            {
                                near = true;
                                break;
                            }
                        }

                        if (!near)
                        {
                            continue;
                        }
                    }
                    else if (origRanks[r] == 0)
                    {
                        continue;
                    }

                    tempRanks[r] = (byte)(origRanks[r] + 1);
                    ulong addKey = TableKey.Encode(tempRanks.Slice(0, length));
                    LookupMinWinJokers(suit, addKey, out int addNo, out int addWith);

                    bool hit = false;
                    // 先查异花色弃牌（O(4) 整数比较）。
                    for (int g2 = 0; g2 < SuitGroupCount; g2++)
                    {
                        if (g2 == g1 || !suitPresent[g2])
                        {
                            continue;
                        }

                        int minAfter = MinWinJokersWithOverrides(
                            baseSumNoPair,
                            baseNoPair,
                            baseWithPair,
                            g1,
                            addNo,
                            addWith,
                            g2,
                            discNoPair[g2],
                            discWithPair[g2]);
                        if (minAfter <= regularTarget)
                        {
                            hit = true;
                            break;
                        }
                    }

                    // 再查同花色弃牌（仅在其余 4 花色仍可达时展开）。
                    if (!hit && otherSumNoPair <= jokerCount + 3)
                    {
                        for (int d = 0; d < length; d++)
                        {
                            if (d == r || origRanks[d] == 0)
                            {
                                continue;
                            }

                            tempRanks[d] = (byte)(origRanks[d] - 1);
                            ulong swapKey = TableKey.Encode(tempRanks.Slice(0, length));
                            tempRanks[d] = origRanks[d];
                            LookupMinWinJokers(suit, swapKey, out int swapNo, out int swapWith);
                            int minAfter = MinWinJokersWithOverrides(
                                baseSumNoPair,
                                baseNoPair,
                                baseWithPair,
                                g1,
                                swapNo,
                                swapWith);
                            if (minAfter <= regularTarget)
                            {
                                hit = true;
                                break;
                            }
                        }
                    }

                    tempRanks[r] = origRanks[r];
                    if (hit)
                    {
                        seen[typeId] = true;
                    }
                }
            }
        }

        if (sevenPairsOneShanten)
        {
            if (jokerActive && visibleCounts[joker.Id] < MaxCopiesPerType)
            {
                seen[joker.Id] = true;
            }

            for (int typeId = 0; typeId < TileTypeCount; typeId++)
            {
                if (rankCounts[typeId] == 1 && visibleCounts[typeId] < MaxCopiesPerType && !(jokerActive && typeId == joker.Id))
                {
                    seen[typeId] = true;
                }
            }
        }

        int liveCopies = 0;
        for (int typeId = 0; typeId < TileTypeCount; typeId++)
        {
            if (seen[typeId])
            {
                liveCopies += Math.Clamp(MaxCopiesPerType - visibleCounts[typeId], 0, MaxCopiesPerType);
            }
        }

        return liveCopies;
    }

    private int EvaluateThirteenOrphansShaping(
        ReadOnlySpan<byte> rankCounts,
        ReadOnlySpan<byte> visibleCounts,
        int jokerCount,
        int wallCount,
        out int liveMissingCopies)
    {
        TileType joker = ActiveJoker;
        bool jokerActive = IsJokerActive(joker);
        int distinctOrphans = 0;
        bool hasOrphanPair = false;
        int deadMissing = 0;
        liveMissingCopies = 0;

        for (int typeId = 0; typeId < TileTypeCount; typeId++)
        {
            if (!IsOrphanType(typeId) || (jokerActive && typeId == joker.Id))
            {
                continue;
            }

            byte count = rankCounts[typeId];
            if (count > 0)
            {
                distinctOrphans++;
                if (count >= 2)
                {
                    hasOrphanPair = true;
                }
            }
            else
            {
                int remaining = Math.Clamp(MaxCopiesPerType - visibleCounts[typeId], 0, MaxCopiesPerType);
                if (remaining == 0)
                {
                    deadMissing++;
                }
                else
                {
                    liveMissingCopies += remaining;
                }
            }
        }

        int orphanSlots = distinctOrphans + (hasOrphanPair ? 1 : 0);
        int shanten13 = ReadyHandSize - orphanSlots - jokerCount;
        if (shanten13 is not (1 or 2))
        {
            return 0;
        }

        if (shanten13 == 2 && (wallCount < ThirteenOrphansTwoShantenMinWall || deadMissing > 0))
        {
            return 0;
        }

        if (shanten13 == 1 && wallCount < ThirteenOrphansOneShantenMinWall)
        {
            return 0;
        }

        int remJokers = jokerActive
            ? Math.Clamp(MaxCopiesPerType - visibleCounts[joker.Id], 0, MaxCopiesPerType)
            : 0;
        if (deadMissing > remJokers)
        {
            return 0;
        }

        return shanten13;
    }

    private bool ShouldProtectSpecialHandFromMeld(
        IReadOnlyList<Tile> hand,
        IReadOnlyList<Meld> melds,
        ReadOnlySpan<byte> visibleCounts,
        int wallCount)
    {
        if (melds.Count != 0 || hand.Count != ReadyHandSize)
        {
            return false;
        }

        Span<byte> rankCounts = stackalloc byte[TileTypeCount];
        int jokerCount = 0;
        for (int i = 0; i < hand.Count; i++)
        {
            Tile tile = hand[i];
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

        int oddCount = 0;
        for (int typeId = 0; typeId < TileTypeCount; typeId++)
        {
            oddCount += rankCounts[typeId] & 1;
        }

        if (oddCount - jokerCount <= 3)
        {
            return true;
        }

        return EvaluateThirteenOrphansShaping(rankCounts, visibleCounts, jokerCount, wallCount, out _) is 1 or 2;
    }

    private static double ComputeHardDiscardAdjustment(
        GameState state,
        byte selfSeat,
        ushort typeId,
        ReadOnlySpan<byte> visibleCounts,
        bool hasThreeMeldOpponent,
        bool canFollowDiscard,
        ushort followTypeId)
    {
        double adjustment = 0.0;

        if (hasThreeMeldOpponent && visibleCounts[typeId] <= 2 && !IsSafeAgainstThreeMeldOpponents(state, selfSeat, typeId))
        {
            adjustment -= TwelveCardContractRiskPenalty;
        }

        int wallCount = state.Wall.Count;
        if (wallCount <= ExposedKongRiskStartWall && visibleCounts[typeId] == 1)
        {
            double progress = (ExposedKongRiskStartWall - wallCount) / (double)ExposedKongRiskStartWall;
            adjustment -= ExposedKongRiskBasePenalty + (ExposedKongRiskMaxExtraPenalty * progress);
        }

        if (canFollowDiscard && typeId == followTypeId)
        {
            adjustment += FollowDiscardBonus;
        }

        return adjustment;
    }

    private static bool HasOpponentWithThreeMelds(GameState state, byte selfSeat)
    {
        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (seat != selfSeat && state.Players[seat].Melds.Count >= 3)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSafeAgainstThreeMeldOpponents(GameState state, byte selfSeat, ushort typeId)
    {
        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (seat == selfSeat || state.Players[seat].Melds.Count < 3)
            {
                continue;
            }

            IReadOnlyList<Tile> discards = state.Players[seat].Discards.Items;
            bool discardedByOpponent = false;
            for (int i = 0; i < discards.Count; i++)
            {
                Tile d = discards[i];
                if (!d.IsUnknown && d.Type.Id == typeId)
                {
                    discardedByOpponent = true;
                    break;
                }
            }

            if (!discardedByOpponent)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetFollowDiscardTypeId(GameState state, PlayerState self, out ushort followTypeId)
    {
        followTypeId = 0;
        if (self.IsBanker || self.Discards.Count != 0)
        {
            return false;
        }

        int bankerSeat = -1;
        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            PlayerState player = state.Players[seat];
            if (player.Melds.Count != 0)
            {
                return false;
            }

            if (player.IsBanker)
            {
                bankerSeat = seat;
            }
        }

        if (bankerSeat < 0)
        {
            return false;
        }

        PlayerState banker = state.Players[bankerSeat];
        if (banker.Discards.Count != 1)
        {
            return false;
        }

        Tile firstDiscard = banker.Discards[0];
        if (firstDiscard.IsUnknown)
        {
            return false;
        }

        ushort targetTypeId = firstDiscard.Type.Id;
        for (int step = 1; step < GameState.PlayerCount; step++)
        {
            int seat = (bankerSeat + step) % GameState.PlayerCount;
            if (seat == self.Seat)
            {
                break;
            }

            PlayerState between = state.Players[seat];
            if (between.Discards.Count != 1)
            {
                return false;
            }

            Tile d = between.Discards[0];
            if (d.IsUnknown || d.Type.Id != targetTypeId)
            {
                return false;
            }
        }

        followTypeId = targetTypeId;
        return true;
    }

    private static bool IsOrphanType(int typeId) =>
        typeId is 0 or 8 or 9 or 17 or 18 or 26 or (>= 27 and <= 33);

    private static bool IsMiddleSuitTile(ushort typeId)
    {
        if (typeId >= 27)
        {
            return false;
        }

        int rank = typeId % 9;
        return rank is >= 1 and <= 7;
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

    private BotDecision DecideEasyDiscard(GameState state, PlayerState self, IReadOnlyList<Tile> hand)
    {
        Span<byte> rankCounts = stackalloc byte[TileTypeCount];
        for (int index = 0; index < hand.Count; index++)
        {
            Tile tile = hand[index];
            if (IsJokerTile(tile) || tile.IsUnknown)
            {
                continue;
            }

            ushort id = tile.Type.Id;
            if (id < TileTypeCount && rankCounts[id] < MaxCopiesPerType)
            {
                rankCounts[id]++;
            }
        }

        Span<bool> triedTypes = stackalloc bool[TileTypeCount];
        double lowestKeepValue = double.PositiveInfinity;
        Tile? bestDiscard = null;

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

            double keepValue = ComputeEasyTileKeepValue(typeId, rankCounts);
            if (!bestDiscard.HasValue || keepValue < lowestKeepValue - ScoreTieEpsilon)
            {
                lowestKeepValue = keepValue;
                bestDiscard = tile;
            }
        }

        if (!bestDiscard.HasValue)
        {
            throw new InvalidOperationException(
                "TableBotPolicy cannot decide: the hand contains no legal discard tile.");
        }

        return new BotDecision(null, bestDiscard);
    }

    private static double ComputeEasyTileKeepValue(ushort typeId, ReadOnlySpan<byte> rankCounts)
    {
        if (typeId >= TileTypeCount)
        {
            return 0.0;
        }

        bool isNumberSuit = typeId < 27;
        double value;
        if (!isNumberSuit)
        {
            value = 0.0;
        }
        else
        {
            int rank = (typeId % 9) + 1;
            value = rank is 1 or 9 ? 1.0 : (rank is 2 or 8 ? 2.0 : 3.0);
        }

        byte count = rankCounts[typeId];
        if (count >= 3)
        {
            value += 18.0;
        }
        else if (count == 2)
        {
            value += 10.0;
        }

        if (isNumberSuit)
        {
            int suitStart = (typeId / 9) * 9;
            int rankIndex = typeId - suitStart;
            bool inSequence =
                (rankIndex >= 2 && rankCounts[suitStart + rankIndex - 2] > 0 && rankCounts[suitStart + rankIndex - 1] > 0)
                || (rankIndex >= 1 && rankIndex <= 7 && rankCounts[suitStart + rankIndex - 1] > 0 && rankCounts[suitStart + rankIndex + 1] > 0)
                || (rankIndex <= 6 && rankCounts[suitStart + rankIndex + 1] > 0 && rankCounts[suitStart + rankIndex + 2] > 0);
            if (inSequence)
            {
                value += 15.0;
            }
            else if ((rankIndex >= 1 && rankCounts[suitStart + rankIndex - 1] > 0)
                || (rankIndex <= 7 && rankCounts[suitStart + rankIndex + 1] > 0))
            {
                value += 7.0;
            }
            else if ((rankIndex >= 2 && rankCounts[suitStart + rankIndex - 2] > 0)
                || (rankIndex <= 6 && rankCounts[suitStart + rankIndex + 2] > 0))
            {
                value += 3.5;
            }
        }

        return value;
    }

    private bool HasNonJokerAfterPong(IReadOnlyList<Tile> hand, Tile targetCard)
    {
        int skipped = 0;
        for (int index = 0; index < hand.Count; index++)
        {
            Tile tile = hand[index];
            if (skipped < 2 && tile.Type.Id == targetCard.Type.Id)
            {
                skipped++;
                continue;
            }

            if (!IsJokerTile(tile))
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
