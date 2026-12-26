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
    private const double ThirteenOrphansOneShantenBaseBonus = 2.4;
    private const double ThirteenOrphansOneShantenLiveWeight = 0.06;
    private const double ThirteenOrphansTwoShantenBaseBonus = 0.35;
    private const double ThirteenOrphansTwoShantenLiveWeight = 0.015;
    private const double ThirteenOrphansTwoShantenMaxDpScore = 2.5;
    private const int ThirteenOrphansOneShantenMinWall = 12;
    private const int ThirteenOrphansTwoShantenMinWall = 50;
    private const double UkeireWeight = 0.04;
    private const double SevenPairsTenpaiEvMultiplier = 1.35;
    private const double ThirteenOrphansTenpaiEvMultiplier = 4.0;
    private const double TwelveCardContractRiskPenalty = 0.35;
    private const int ExposedKongRiskStartWall = 20;
    private const double ExposedKongRiskBasePenalty = 0.03;
    private const double ExposedKongRiskMaxExtraPenalty = 0.03;
    private const int SupplementKongRiskStartWall = 28;
    private const double SupplementKongRiskExtraThreshold = 0.5;
    private const double FollowDiscardBonus = 0.03;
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

        if (Difficulty == BotDifficulty.Easy
            && HasSkill(context, SkillId.Kong)
            && !state.IsWallEmpty
            && ActiveVerifier.Verify(state, self, SkillId.Kong, null, null))
        {
            return new BotDecision(SkillId.Kong, null);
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
        double currentScore = Evaluate13TileHand(hand, melds, visibleCounts, state.Wall.Count, includeUkeire: false);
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
                double afterKongScore = Evaluate13TileHand(afterKongHand, simMelds, visibleCounts, state.Wall.Count, includeUkeire: false);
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

            double score = Evaluate13TileHand(buffer, simMelds, visibleCounts, wallCount, includeUkeire: false);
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
        ReadOnlySpan<byte> visibleCounts,
        int wallCount,
        bool includeUkeire = true)
    {
        Span<byte> rankCounts = stackalloc byte[TileTypeCount];
        Span<ulong> suitKeys = stackalloc ulong[SuitGroupCount];
        Span<bool> suitPresent = stackalloc bool[SuitGroupCount];
        Span<double> suitBestNoPair = stackalloc double[SuitGroupCount];
        Span<double> suitBestWithPair = stackalloc double[SuitGroupCount];
        Span<bool> suitHasWithPair = stackalloc bool[SuitGroupCount];

        double tableScore = ComputeTableEfficiencyScore(
            hand,
            melds.Count,
            rankCounts,
            suitKeys,
            suitPresent,
            suitBestNoPair,
            suitBestWithPair,
            suitHasWithPair,
            out double dpScore,
            out int jokerCount,
            out int oddCount);

        bool mayWinRegular = CanPossiblyWinRegularWithOneMoreTile(suitKeys, suitPresent, jokerCount);
        bool mayWinSevenPairs = melds.Count == 0 && hand.Count == ReadyHandSize && oddCount <= jokerCount + 1;
        bool mayWinThirteenOrphans = melds.Count == 0 && hand.Count == ReadyHandSize;

        if (!mayWinRegular && !mayWinSevenPairs && !mayWinThirteenOrphans)
        {
            if (includeUkeire && Difficulty == BotDifficulty.Hard && !(melds.Count == 0 && oddCount - jokerCount <= 3))
            {
                tableScore += ComputeVisibleUkeireBonus(
                    rankCounts,
                    visibleCounts,
                    suitBestNoPair,
                    suitBestWithPair,
                    suitHasWithPair,
                    dpScore,
                    jokerCount);
            }

            return tableScore;
        }

        Span<bool> seenWaits = stackalloc bool[TileTypeCount];
        Span<double> waitEvMultiplier = stackalloc double[TileTypeCount];
        int waitTypeCount = 0;
        int liveWaitCopies = 0;

        TileType joker = ActiveJoker;
        bool checkVisible = Difficulty != BotDifficulty.Easy;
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
                        if (checkVisible)
                        {
                            liveWaitCopies += Math.Clamp(MaxCopiesPerType - visibleCounts[id], 0, MaxCopiesPerType);
                        }
                    }

                    if (waitEvMultiplier[id] < 1.0)
                    {
                        waitEvMultiplier[id] = 1.0;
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
                        if (checkVisible)
                        {
                            liveWaitCopies += Math.Clamp(MaxCopiesPerType - visibleCounts[id], 0, MaxCopiesPerType);
                        }
                    }

                    if (waitEvMultiplier[id] < SevenPairsTenpaiEvMultiplier)
                    {
                        waitEvMultiplier[id] = SevenPairsTenpaiEvMultiplier;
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
                        if (checkVisible)
                        {
                            liveWaitCopies += Math.Clamp(MaxCopiesPerType - visibleCounts[id], 0, MaxCopiesPerType);
                        }
                    }

                    if (waitEvMultiplier[id] < ThirteenOrphansTenpaiEvMultiplier)
                    {
                        waitEvMultiplier[id] = ThirteenOrphansTenpaiEvMultiplier;
                    }
                }
            }
        }

        if (Difficulty == BotDifficulty.Easy)
        {
            if (waitTypeCount > 0)
            {
                return LiveTenpaiBaseScore + (waitTypeCount * LiveWaitTypeWeight) + tableScore;
            }

            return tableScore;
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

        if (isHard)
        {
            if (includeUkeire && !(melds.Count == 0 && oddCount - jokerCount <= 3))
            {
                tableScore += ComputeVisibleUkeireBonus(
                    rankCounts,
                    visibleCounts,
                    suitBestNoPair,
                    suitBestWithPair,
                    suitHasWithPair,
                    dpScore,
                    jokerCount);
            }

            if (melds.Count == 0 && hand.Count == ReadyHandSize)
            {
                tableScore += ComputeThirteenOrphansShapingBonus(rankCounts, visibleCounts, jokerCount, wallCount, dpScore);
            }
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
        Span<double> suitBestNoPair,
        Span<double> suitBestWithPair,
        Span<bool> suitHasWithPair,
        out double dpScore,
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

            LookupBestAiProbabilities(
                SuitOf(group),
                key,
                out double bestNoPair,
                out double bestWithPair,
                out bool hasWithPairRow);

            suitBestNoPair[group] = bestNoPair;
            suitBestWithPair[group] = bestWithPair;
            suitHasWithPair[group] = hasWithPairRow;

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

        dpScore = double.IsFinite(hasPair) ? hasPair : noPair;
        if (jokerCount >= 2)
        {
            dpScore = Math.Max(dpScore, noPair);
        }
        else if (jokerCount == 1)
        {
            dpScore = Math.Max(dpScore, noPair - SingleJokerNoPairPenalty);
        }

        double score = dpScore;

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

    private void LookupBestAiProbabilities(
        SuitType suit,
        ulong key,
        out double bestNoPair,
        out double bestWithPair,
        out bool hasWithPairRow)
    {
        bestNoPair = 0.0;
        bestWithPair = double.NegativeInfinity;
        bool hasNoPairRow = false;
        hasWithPairRow = false;

        if (_tables.TryGetAiRows(suit, key, out IReadOnlyList<AiRow> rows))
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
    }

    private double ComputeVisibleUkeireBonus(
        ReadOnlySpan<byte> rankCounts,
        ReadOnlySpan<byte> visibleCounts,
        ReadOnlySpan<double> suitBestNoPair,
        ReadOnlySpan<double> suitBestWithPair,
        ReadOnlySpan<bool> suitHasWithPair,
        double baseDpScore,
        int jokerCount)
    {
        double baseNoPairSum = 0.0;
        for (int g = 0; g < SuitGroupCount; g++)
        {
            baseNoPairSum += suitBestNoPair[g];
        }

        TileType joker = ActiveJoker;
        bool jokerActive = IsJokerActive(joker);
        double weightedGain = 0.0;
        Span<byte> tempRanks = stackalloc byte[9];

        for (int group = 0; group < SuitGroupCount; group++)
        {
            (int offset, int length) = GroupRange(group);
            ReadOnlySpan<byte> origRanks = rankCounts.Slice(offset, length);

            bool anyInSuit = false;
            for (int r = 0; r < length; r++)
            {
                if (origRanks[r] != 0)
                {
                    anyInSuit = true;
                    break;
                }
            }

            if (!anyInSuit)
            {
                continue;
            }

            double otherNoPairSum = baseNoPairSum - suitBestNoPair[group];
            double bestOtherPairDiff = double.NegativeInfinity;
            bool hasOtherPair = false;
            for (int other = 0; other < SuitGroupCount; other++)
            {
                if (other == group || !suitHasWithPair[other])
                {
                    continue;
                }

                double diff = suitBestWithPair[other] - suitBestNoPair[other];
                if (!hasOtherPair || diff > bestOtherPairDiff)
                {
                    bestOtherPairDiff = diff;
                    hasOtherPair = true;
                }
            }

            SuitType suit = SuitOf(group);
            origRanks.CopyTo(tempRanks);
            bool isNumberSuit = group < 3;

            for (int r = 0; r < length; r++)
            {
                if (origRanks[r] >= MaxCopiesPerType)
                {
                    continue;
                }

                int typeId = offset + r;
                if (jokerActive && typeId == joker.Id)
                {
                    continue;
                }

                int remaining = MaxCopiesPerType - visibleCounts[typeId];
                if (remaining <= 0)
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
                ulong nextKey = TableKey.Encode(tempRanks.Slice(0, length));
                tempRanks[r] = origRanks[r];

                LookupBestAiProbabilities(
                    suit,
                    nextKey,
                    out double nextSuitNoPair,
                    out double nextSuitWithPair,
                    out bool nextSuitHasWithPair);

                double nextNoPair = otherNoPairSum + nextSuitNoPair;
                double nextHasPair = double.NegativeInfinity;
                if (hasOtherPair)
                {
                    nextHasPair = nextNoPair + bestOtherPairDiff;
                }

                if (nextSuitHasWithPair)
                {
                    double candidate = otherNoPairSum + nextSuitWithPair;
                    if (candidate > nextHasPair)
                    {
                        nextHasPair = candidate;
                    }
                }

                double nextScore = double.IsFinite(nextHasPair) ? nextHasPair : nextNoPair;
                if (jokerCount >= 2)
                {
                    nextScore = Math.Max(nextScore, nextNoPair);
                }
                else if (jokerCount == 1)
                {
                    nextScore = Math.Max(nextScore, nextNoPair - SingleJokerNoPairPenalty);
                }

                double gain = nextScore - baseDpScore;
                if (gain > 0.0)
                {
                    weightedGain += (remaining / (double)MaxCopiesPerType) * gain;
                }
            }
        }

        return weightedGain * UkeireWeight;
    }

    private double ComputeThirteenOrphansShapingBonus(
        ReadOnlySpan<byte> rankCounts,
        ReadOnlySpan<byte> visibleCounts,
        int jokerCount,
        int wallCount,
        double dpScore = 0.0)
    {
        TileType joker = ActiveJoker;
        bool jokerActive = IsJokerActive(joker);
        int distinctOrphans = 0;
        bool hasOrphanPair = false;
        int deadMissing = 0;
        int liveMissingCopies = 0;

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
            return 0.0;
        }

        if (shanten13 == 2 && (wallCount < ThirteenOrphansTwoShantenMinWall || dpScore >= ThirteenOrphansTwoShantenMaxDpScore))
        {
            return 0.0;
        }

        if (shanten13 == 1 && wallCount < ThirteenOrphansOneShantenMinWall)
        {
            return 0.0;
        }

        int remJokers = jokerActive
            ? Math.Clamp(MaxCopiesPerType - visibleCounts[joker.Id], 0, MaxCopiesPerType)
            : 0;
        if (shanten13 == 2 && deadMissing > 0)
        {
            return 0.0;
        }

        if (deadMissing > remJokers)
        {
            return 0.0;
        }

        return shanten13 == 1
            ? ThirteenOrphansOneShantenBaseBonus + (liveMissingCopies * ThirteenOrphansOneShantenLiveWeight)
            : ThirteenOrphansTwoShantenBaseBonus + (liveMissingCopies * ThirteenOrphansTwoShantenLiveWeight);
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

        return ComputeThirteenOrphansShapingBonus(rankCounts, visibleCounts, jokerCount, wallCount) > 0.0;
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
