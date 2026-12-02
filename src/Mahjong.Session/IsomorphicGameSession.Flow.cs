using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Session;

/// <summary>
/// 同构会话流程（D25）：单根动作协程推进 8 局，所有随机标量、牌面揭示与决策裁决均经成对
/// <see cref="ISyncChannel"/> API 同步；自己回合为单一 <see cref="DecisionKind.TurnAction"/>，
/// 弃牌与抢杠响应点恒开窗且对无候选座位由权威隐式自动 Pass（全桌无候选 0 延迟）。
/// </summary>
public sealed partial class IsomorphicGameSession
{
    private IEnumerator<ActionState> RunGameLoop()
    {
        byte bankerSeat = 0;
        byte dealerStreak = 1;

        for (byte roundNo = 1; roundNo <= RoundController.TotalRounds; roundNo++)
        {
            if (roundNo == 1)
            {
                long authorityBanker = _rng.NextUInt() % GameState.PlayerCount;
                long syncedBanker = 0;
                while (!_channel.TrySyncValue(SyncTag.Banker, authorityBanker, out syncedBanker))
                {
                    yield return ActionState.WaitUntil(() => true);
                }

                bankerSeat = (byte)syncedBanker;
            }

            bool roundFinished = false;
            _state.RoundNo = roundNo;
            _state.Deal(_rng, bankerSeat);

            _presentation.OnRoundStarted(roundNo, bankerSeat, (ushort)_state.Wall.Count, dealerStreak);

            // 发牌私有揭示：四座各自 13 张，仅对目标座位与全景流可见。
            for (byte seatIndex = 0; seatIndex < GameState.PlayerCount; seatIndex++)
            {
                PlayerState dealtPlayer = _state.Players[seatIndex];
                for (int slot = 0; slot < dealtPlayer.Hand.Count; slot++)
                {
                    Tile tile = dealtPlayer.Hand[slot];
                    while (!_channel.TrySyncReveal(
                        ZoneKind.Hand,
                        seatIndex,
                        slot,
                        tile,
                        RevealReason.Deal,
                        privateViewerSeat: seatIndex,
                        out _))
                    {
                        yield return ActionState.WaitUntil(() => true);
                    }
                }

                _presentation.OnDealt(seatIndex, dealtPlayer.Hand.Items);
            }

            byte seat = bankerSeat;
            _presentation.OnTurnStarted(seat, _scheduler.Tick + _config.TurnTimeoutTicks);

            Tile firstDrawn = _state.DrawFromWall(seat);
            _lastDrawSource = DrawSource.Normal;
            int firstDrawnSlot = _state.Players[seat].Hand.Count - 1;
            Tile resolvedFirst = default;
            while (!_channel.TrySyncReveal(
                ZoneKind.Hand,
                seat,
                firstDrawnSlot,
                firstDrawn,
                RevealReason.Draw,
                privateViewerSeat: seat,
                out resolvedFirst))
            {
                yield return ActionState.WaitUntil(() => true);
            }

            _presentation.OnDrew(seat, resolvedFirst, (ushort)_state.Wall.Count);
            bool hasDrawn = true;

            while (!roundFinished)
            {
                PlayerState player = _state.Players[seat];

                // A. 单一回合决策点 AskTurnAction(seat)
                ActionAnswerBox turnAnswerBox = new();
                IEnumerator<ActionState> askTurn = AskTurnAction(seat, allowWinAndKong: hasDrawn, turnAnswerBox);
                while (askTurn.MoveNext())
                {
                    yield return askTurn.Current;
                }

                ActionAnswerPayload turnAnswer = turnAnswerBox.Value;
                if (turnAnswer.Verb == CommandVerb.Win)
                {
                    // 赢家暗手牌公开揭示 → 五步结算（含中马公开揭示）
                    IEnumerator<ActionState> revealWinner = RevealPlayerHandPublic(seat, RevealReason.Showdown);
                    while (revealWinner.MoveNext())
                    {
                        yield return revealWinner.Current;
                    }

                    byte nextBanker = CompleteSelfDrawnWin(roundNo, bankerSeat, seat, dealerStreak);
                    dealerStreak = seat == bankerSeat ? (byte)(dealerStreak + 1) : (byte)1;
                    bankerSeat = nextBanker;
                    roundFinished = true;
                    break;
                }

                if (turnAnswer.Verb == CommandVerb.Kong)
                {
                    SelfKongOutcome kongOutcome = new();
                    IEnumerator<ActionState> kongRoutine = ExecuteSelfKong(
                        seat,
                        turnAnswer.Slot,
                        roundNo,
                        bankerSeat,
                        dealerStreak,
                        kongOutcome);
                    while (kongRoutine.MoveNext())
                    {
                        yield return kongRoutine.Current;
                    }

                    if (kongOutcome.RobbingKongWon)
                    {
                        dealerStreak = kongOutcome.WinnerSeat == bankerSeat ? (byte)(dealerStreak + 1) : (byte)1;
                        bankerSeat = kongOutcome.WinnerSeat;
                        roundFinished = true;
                        break;
                    }

                    hasDrawn = true;
                    continue;
                }

                // Discard：先公开揭示手牌槽位，再执行出牌
                int discardSlot = turnAnswer.Slot;
                Tile discardTile = player.Hand[discardSlot];
                Tile resolvedDiscard = default;
                while (!_channel.TrySyncReveal(
                    ZoneKind.Hand,
                    seat,
                    discardSlot,
                    discardTile,
                    RevealReason.Discard,
                    privateViewerSeat: null,
                    out resolvedDiscard))
                {
                    yield return ActionState.WaitUntil(() => true);
                }

                _state.Discard(seat, discardSlot);
                _lastDrawSource = DrawSource.Normal;
                _presentation.OnDiscarded(seat, player.Discards.Count - 1, resolvedDiscard);
                hasDrawn = false;

                // B. 弃牌响应点：恒开窗 + 服务端隐式自动 Pass（无候选时 0 延迟产出 Pass）
                ActionAnswerBox responseBox = new();
                IEnumerator<ActionState> askResponse = AskDiscardResponse(seat, resolvedDiscard, responseBox);
                while (askResponse.MoveNext())
                {
                    yield return askResponse.Current;
                }

                ActionAnswerPayload responseAnswer = responseBox.Value;
                if (responseAnswer.Verb is CommandVerb.Pong or CommandVerb.Kong)
                {
                    byte responderSeat = responseAnswer.Seat;
                    SkillId skill = responseAnswer.Verb == CommandVerb.Kong ? SkillId.Kong : SkillId.Pong;
                    IEnumerator<ActionState> commitResponse = CommitResponseSkill(
                        responderSeat,
                        skill,
                        resolvedDiscard,
                        seat);
                    while (commitResponse.MoveNext())
                    {
                        yield return commitResponse.Current;
                    }

                    seat = responderSeat;
                    hasDrawn = skill == SkillId.Kong;
                    continue;
                }

                // C. 无人响应：墙空即流局，否则下家摸牌开始新回合
                byte nextSeat = (byte)((seat + 1) % GameState.PlayerCount);
                if (_state.IsWallEmpty)
                {
                    for (byte revealSeat = 0; revealSeat < GameState.PlayerCount; revealSeat++)
                    {
                        IEnumerator<ActionState> revealAll = RevealPlayerHandPublic(revealSeat, RevealReason.Showdown);
                        while (revealAll.MoveNext())
                        {
                            yield return revealAll.Current;
                        }
                    }

                    CompleteDrawRound(roundNo, bankerSeat);
                    roundFinished = true;
                    break;
                }

                _state.CurrentSeat = nextSeat;
                seat = nextSeat;
                _presentation.OnTurnStarted(seat, _scheduler.Tick + _config.TurnTimeoutTicks);

                Tile nextDrawn = _state.DrawFromWall(seat);
                _lastDrawSource = DrawSource.Normal;
                int nextDrawnSlot = _state.Players[seat].Hand.Count - 1;
                Tile resolvedNextDrawn = default;
                while (!_channel.TrySyncReveal(
                    ZoneKind.Hand,
                    seat,
                    nextDrawnSlot,
                    nextDrawn,
                    RevealReason.Draw,
                    privateViewerSeat: seat,
                    out resolvedNextDrawn))
                {
                    yield return ActionState.WaitUntil(() => true);
                }

                _presentation.OnDrew(seat, resolvedNextDrawn, (ushort)_state.Wall.Count);
                hasDrawn = true;
            }
        }

        short[] totals = CopyScores(_scores.TotalScores);
        MarkAllSeatsOffline();
        _presentation.OnGameEnded(totals, RoundRanking.Rank(totals), _replayId);
        _gameOver = true;
        yield return ActionState.Complete();
    }

    /// <summary>
    /// 单一回合决策点：合并自摸/七对、暗杠/补杠与出牌为 <see cref="DecisionKind.TurnAction"/>。
    /// 到达 <c>deadlineTick</c> 时按手牌槽位升序选第一张合法牌自动出牌。
    /// </summary>
    private IEnumerator<ActionState> AskTurnAction(byte seat, bool allowWinAndKong, ActionAnswerBox output)
    {
        long decisionId = ++_decisionId;
        long startTick = _scheduler.Tick;
        long deadlineTick = startTick + _config.TurnTimeoutTicks;
        DecisionContext context = new(decisionId, DecisionKind.TurnAction, startTick, deadlineTick, TargetTile: null);

        bool[] participating = new bool[GameState.PlayerCount];
        participating[seat] = true;
        ActiveDecisionState active = new(context, participating);
        _activeDecision = active;

        _activeProxies[seat].BeginDecision(in context, _state, _verifier);

        ActionAnswerPayload? decided = null;
        while (decided is null)
        {
            if (_activeProxies[seat].TryPollSubmission(decisionId, out GameCommand cmd)
                && TryValidateTurnCommand(seat, allowWinAndKong, cmd, out CommandVerb verb, out ushort slot))
            {
                decided = new ActionAnswerPayload(decisionId, seat, verb, slot, _scheduler.Tick);
                break;
            }

            if (_scheduler.Tick >= active.Context.DeadlineTick)
            {
                int autoSlot = FindAutoDiscardSlot(_state.Players[seat]);
                decided = new ActionAnswerPayload(decisionId, seat, CommandVerb.Discard, (ushort)autoSlot, _scheduler.Tick);
                break;
            }

            yield return ActionState.WaitUntil(() => true);
        }

        _activeDecision = null;
        _activeProxies[seat].EndDecision(decisionId);

        ActionAnswerPayload resolved = default;
        while (!_channel.TrySyncAnswer(decisionId, decided, out resolved))
        {
            yield return ActionState.WaitUntil(() => true);
        }

        output.Value = resolved;
    }

    /// <summary>
    /// 弃牌并发响应点（恒开窗 + 服务端隐式自动 Pass）：无候选时当拍 0 额外 tick 直出 Pass；
    /// 有候选时等待候选提交或超时，按「杠 &gt; 碰 → arrivalSeq → 座位升序」裁决。
    /// </summary>
    private IEnumerator<ActionState> AskDiscardResponse(byte discarderSeat, Tile discard, ActionAnswerBox output)
    {
        long decisionId = ++_decisionId;
        long startTick = _scheduler.Tick;
        long deadlineTick = startTick + _config.ResponseTimeoutTicks;
        DecisionContext context = new(decisionId, DecisionKind.DiscardResponse, startTick, deadlineTick, discard);

        bool[] canPong = new bool[GameState.PlayerCount];
        bool[] canKong = new bool[GameState.PlayerCount];
        bool[] waiting = new bool[GameState.PlayerCount];
        int waitingCount = 0;

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (seat == discarderSeat)
            {
                continue;
            }

            PlayerState candidate = _state.Players[seat];
            canPong[seat] = _verifier.Verify(_state, candidate, SkillId.Pong, card: null, targetCard: discard);
            canKong[seat] = _verifier.Verify(_state, candidate, SkillId.Kong, card: null, targetCard: discard);
            if (canPong[seat] || canKong[seat])
            {
                waiting[seat] = true;
                waitingCount++;
            }
        }

        ActionAnswerPayload decided;
        if (waitingCount == 0)
        {
            // 三座均无合法动作：内部隐式自动 Pass，当拍 0 额外 tick 直出 Pass。
            decided = new ActionAnswerPayload(decisionId, Meld.NoTargetSeat, CommandVerb.Pass, 0, _scheduler.Tick);
        }
        else
        {
            ActiveDecisionState active = new(context, waiting);
            _activeDecision = active;

            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                if (waiting[seat])
                {
                    _activeProxies[seat].BeginDecision(in context, _state, _verifier);
                }
            }

            bool[] answered = new bool[GameState.PlayerCount];
            CommandVerb[] verbs = new CommandVerb[GameState.PlayerCount];
            long[] arrivalTicks = new long[GameState.PlayerCount];
            int answeredCount = 0;

            while (true)
            {
                for (byte seat = 0; seat < GameState.PlayerCount; seat++)
                {
                    if (!waiting[seat] || answered[seat])
                    {
                        continue;
                    }

                    if (_activeProxies[seat].TryPollSubmission(decisionId, out GameCommand cmd)
                        && TryValidateDiscardResponseCommand(seat, canPong[seat], canKong[seat], cmd, out CommandVerb verb))
                    {
                        answered[seat] = true;
                        active.MarkAnswered(seat);
                        verbs[seat] = verb;
                        arrivalTicks[seat] = _scheduler.Tick;
                        answeredCount++;
                    }
                }

                if (answeredCount == waitingCount || _scheduler.Tick >= active.Context.DeadlineTick)
                {
                    break;
                }

                yield return ActionState.WaitUntil(() => true);
            }

            _activeDecision = null;
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                if (waiting[seat])
                {
                    _activeProxies[seat].EndDecision(decisionId);
                }
            }

            decided = ArbitrateDiscardResponse(decisionId, waiting, answered, verbs, arrivalTicks, _scheduler.Tick);
        }

        ActionAnswerPayload resolved = default;
        while (!_channel.TrySyncAnswer(decisionId, decided, out resolved))
        {
            yield return ActionState.WaitUntil(() => true);
        }

        output.Value = resolved;
    }

    /// <summary>
    /// 补杠抢杠并发响应点（恒开窗 + 服务端隐式自动 Pass）：无候选时当拍 0 额外 tick 直出 Pass；
    /// 有候选时等待候选提交或超时，已提交 Win 中座位号最小者胜出。
    /// </summary>
    private IEnumerator<ActionState> AskRobbingKongResponse(byte kongSeat, Tile fourthTile, ActionAnswerBox output)
    {
        long decisionId = ++_decisionId;
        long startTick = _scheduler.Tick;
        long deadlineTick = startTick + _config.ResponseTimeoutTicks;
        DecisionContext context = new(decisionId, DecisionKind.RobbingKongResponse, startTick, deadlineTick, fourthTile);

        bool[] waiting = new bool[GameState.PlayerCount];
        int waitingCount = 0;

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (seat == kongSeat)
            {
                continue;
            }

            if (CanRobbingKongWin(_state.Players[seat], fourthTile))
            {
                waiting[seat] = true;
                waitingCount++;
            }
        }

        ActionAnswerPayload decided;
        if (waitingCount == 0)
        {
            decided = new ActionAnswerPayload(decisionId, Meld.NoTargetSeat, CommandVerb.Pass, 0, _scheduler.Tick);
        }
        else
        {
            ActiveDecisionState active = new(context, waiting);
            _activeDecision = active;

            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                if (waiting[seat])
                {
                    _activeProxies[seat].BeginDecision(in context, _state, _verifier);
                }
            }

            bool[] answered = new bool[GameState.PlayerCount];
            CommandVerb[] verbs = new CommandVerb[GameState.PlayerCount];
            int answeredCount = 0;

            while (true)
            {
                for (byte seat = 0; seat < GameState.PlayerCount; seat++)
                {
                    if (!waiting[seat] || answered[seat])
                    {
                        continue;
                    }

                    if (_activeProxies[seat].TryPollSubmission(decisionId, out GameCommand cmd)
                        && TryValidateRobbingKongCommand(seat, cmd, out CommandVerb verb))
                    {
                        answered[seat] = true;
                        active.MarkAnswered(seat);
                        verbs[seat] = verb;
                        answeredCount++;
                    }
                }

                if (answeredCount == waitingCount || _scheduler.Tick >= active.Context.DeadlineTick)
                {
                    break;
                }

                yield return ActionState.WaitUntil(() => true);
            }

            _activeDecision = null;
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                if (waiting[seat])
                {
                    _activeProxies[seat].EndDecision(decisionId);
                }
            }

            byte winnerSeat = Meld.NoTargetSeat;
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                if (waiting[seat] && answered[seat] && verbs[seat] == CommandVerb.Win)
                {
                    winnerSeat = seat;
                    break;
                }
            }

            decided = winnerSeat != Meld.NoTargetSeat
                ? new ActionAnswerPayload(decisionId, winnerSeat, CommandVerb.Win, 0, _scheduler.Tick)
                : new ActionAnswerPayload(decisionId, Meld.NoTargetSeat, CommandVerb.Pass, 0, _scheduler.Tick);
        }

        ActionAnswerPayload resolved = default;
        while (!_channel.TrySyncAnswer(decisionId, decided, out resolved))
        {
            yield return ActionState.WaitUntil(() => true);
        }

        output.Value = resolved;
    }

    /// <summary>
    /// 执行自己回合的杠（补杠或暗杠）：
    /// 补杠先按显式 <paramref name="answerSlot"/> 公开揭示第 4 张牌并进入抢杠响应点，
    /// 未被抢杠时调 <see cref="KongSkill.CommitSupplementAt"/> 显式升级对应碰并私密揭示补牌；
    /// 暗杠先公开揭示 4 张手牌再声明暗杠并私密揭示补牌。
    /// </summary>
    private IEnumerator<ActionState> ExecuteSelfKong(
        byte seat,
        ushort answerSlot,
        byte roundNo,
        byte bankerSeat,
        byte dealerStreak,
        SelfKongOutcome outcome)
    {
        PlayerState player = _state.Players[seat];
        int slot = answerSlot;

        if (IsSupplementKongSlot(player, slot))
        {
            Tile fourthTile = player.Hand[slot];
            Tile resolvedFourth = default;
            while (!_channel.TrySyncReveal(
                ZoneKind.Hand,
                seat,
                slot,
                fourthTile,
                RevealReason.MeldMaterial,
                privateViewerSeat: null,
                out resolvedFourth))
            {
                yield return ActionState.WaitUntil(() => true);
            }

            if (_robbingKong)
            {
                ActionAnswerBox robbingBox = new();
                IEnumerator<ActionState> askRob = AskRobbingKongResponse(seat, resolvedFourth, robbingBox);
                while (askRob.MoveNext())
                {
                    yield return askRob.Current;
                }

                ActionAnswerPayload robAnswer = robbingBox.Value;
                if (robAnswer.Verb == CommandVerb.Win)
                {
                    byte winnerSeat = robAnswer.Seat;
                    IEnumerator<ActionState> revealWinner = RevealPlayerHandPublic(winnerSeat, RevealReason.Showdown);
                    while (revealWinner.MoveNext())
                    {
                        yield return revealWinner.Current;
                    }

                    outcome.RobbingKongWon = true;
                    outcome.WinnerSeat = winnerSeat;
                    CompleteRobbingKongWin(roundNo, bankerSeat, winnerSeat, seat, resolvedFourth, slot, dealerStreak);
                    yield break;
                }
            }

            List<Meld> pongsBefore = CollectPongs(player);
            _kongSkill.CommitSupplementAt(_state, player, slot);
            Meld upgraded = FindUpgradedPong(pongsBefore);

            _presentation.OnMeld(seat, MeldKind.KongSupplement, upgraded.Tiles, Meld.NoTargetSeat);
            _scores.ApplyKong(seat, MeldKind.KongSupplement);

            int supplementSlot = player.Hand.Count - 1;
            Tile supplement = player.Hand[supplementSlot];
            _lastDrawSource = DrawSource.KongSupplement;
            Tile resolvedSupplement = default;
            while (!_channel.TrySyncReveal(
                ZoneKind.Hand,
                seat,
                supplementSlot,
                supplement,
                RevealReason.KongDraw,
                privateViewerSeat: seat,
                out resolvedSupplement))
            {
                yield return ActionState.WaitUntil(() => true);
            }

            _presentation.OnDrew(seat, resolvedSupplement, (ushort)_state.Wall.Count);
            yield break;
        }

        // 暗杠：定位 4 张同牌种手牌槽位，先公开揭示再声明暗杠并私密揭示补牌
        int[] concealedSlots = FindConcealedKongSlots(player, slot)
            ?? throw new InvalidOperationException($"座位 {seat} 在槽位 {slot} 无法构成暗杠或补杠。");

        for (int index = 0; index < concealedSlots.Length; index++)
        {
            int handSlot = concealedSlots[index];
            Tile material = player.Hand[handSlot];
            while (!_channel.TrySyncReveal(
                ZoneKind.Hand,
                seat,
                handSlot,
                material,
                RevealReason.MeldMaterial,
                privateViewerSeat: null,
                out _))
            {
                yield return ActionState.WaitUntil(() => true);
            }
        }

        Meld concealedMeld = _state.DeclareMeld(seat, MeldKind.KongConcealed, concealedSlots, Meld.NoTargetSeat, null);
        Tile concealedSupplement = _state.DrawFromTail(seat);
        _state.CurrentSeat = seat;

        _presentation.OnMeld(seat, MeldKind.KongConcealed, concealedMeld.Tiles, Meld.NoTargetSeat);
        _scores.ApplyKong(seat, MeldKind.KongConcealed);

        int drawSlot = player.Hand.Count - 1;
        _lastDrawSource = DrawSource.KongConcealed;
        Tile resolvedConcealedDraw = default;
        while (!_channel.TrySyncReveal(
            ZoneKind.Hand,
            seat,
            drawSlot,
            concealedSupplement,
            RevealReason.KongDraw,
            privateViewerSeat: seat,
            out resolvedConcealedDraw))
        {
            yield return ActionState.WaitUntil(() => true);
        }

        _presentation.OnDrew(seat, resolvedConcealedDraw, (ushort)_state.Wall.Count);
    }

    /// <summary>响应窗口胜者提交碰或明杠：先公开揭示参与副露的手牌材料，再执行 Commit。</summary>
    private IEnumerator<ActionState> CommitResponseSkill(
        byte winnerSeat,
        SkillId skill,
        Tile discard,
        byte discarderSeat)
    {
        PlayerState player = _state.Players[winnerSeat];
        int required = skill == SkillId.Kong ? 3 : 2;
        int[] materialSlots = FindHandSlotsOfType(player, discard.Type.Id, required)
            ?? throw new InvalidOperationException($"响应窗口胜者座位 {winnerSeat} 缺少 {required} 张匹配手牌。");

        for (int index = 0; index < materialSlots.Length; index++)
        {
            int handSlot = materialSlots[index];
            Tile material = player.Hand[handSlot];
            while (!_channel.TrySyncReveal(
                ZoneKind.Hand,
                winnerSeat,
                handSlot,
                material,
                RevealReason.MeldMaterial,
                privateViewerSeat: null,
                out _))
            {
                yield return ActionState.WaitUntil(() => true);
            }
        }

        int meldsBefore = player.Melds.Count;
        var context = new SkillContext(_state, player, targetCard: discard, targetSeat: discarderSeat);

        MeldKind kind;
        if (skill == SkillId.Pong)
        {
            _pongSkill.Commit(context);
            kind = MeldKind.Pong;
        }
        else
        {
            _kongSkill.Commit(context);
            kind = MeldKind.KongExposed;
        }

        Meld meld = player.Melds[meldsBefore];
        _presentation.OnMeld(winnerSeat, kind, meld.Tiles, discarderSeat);

        if (kind == MeldKind.KongExposed)
        {
            _scores.ApplyKong(winnerSeat, kind, discarderSeat);
            int supplementSlot = player.Hand.Count - 1;
            Tile supplement = player.Hand[supplementSlot];
            _lastDrawSource = DrawSource.KongExposed;
            Tile resolvedSupplement = default;
            while (!_channel.TrySyncReveal(
                ZoneKind.Hand,
                winnerSeat,
                supplementSlot,
                supplement,
                RevealReason.KongDraw,
                privateViewerSeat: winnerSeat,
                out resolvedSupplement))
            {
                yield return ActionState.WaitUntil(() => true);
            }

            _presentation.OnDrew(winnerSeat, resolvedSupplement, (ushort)_state.Wall.Count);
        }
        else
        {
            _lastDrawSource = DrawSource.Normal;
        }
    }

    /// <summary>公开揭示指定座位的全部手牌（胡牌摊牌或流局摊牌）。</summary>
    private IEnumerator<ActionState> RevealPlayerHandPublic(byte seat, RevealReason reason)
    {
        PlayerState player = _state.Players[seat];
        for (int slot = 0; slot < player.Hand.Count; slot++)
        {
            Tile tile = player.Hand[slot];
            while (!_channel.TrySyncReveal(
                ZoneKind.Hand,
                seat,
                slot,
                tile,
                reason,
                privateViewerSeat: null,
                out _))
            {
                yield return ActionState.WaitUntil(() => true);
            }
        }
    }

    private byte CompleteSelfDrawnWin(byte roundNo, byte bankerSeat, byte winnerSeat, byte dealerStreak)
    {
        PlayerState winner = _state.Players[winnerSeat];
        bool sevenPairs = _wins.IsSevenPairs(winner.Hand.Items, _joker);
        bool standard = _wins.IsWin(winner.Hand.Items, winner.Melds, _joker) && !sevenPairs;
        if (!sevenPairs && !standard)
        {
            throw new InvalidOperationException("自摸结算时手牌既非七对也非常规胡。");
        }

        bool hasJoker = _jokerActive && ContainsTileType(winner.Hand.Items, _joker.Id);
        bool kongUpFlower = _lastDrawSource != DrawSource.Normal;

        if (sevenPairs)
        {
            _scores.ApplySevenPairsSelfDrawn(winnerSeat, hasJoker);
        }
        else if (TryGetKongUpFlowerPayer(winner, out byte kongUpFlowerPayer))
        {
            _scores.ApplyKongUpFlowerContract(
                winnerSeat,
                kongUpFlowerPayer,
                BaseScorePer(hasJoker, sevenPairs: false),
                hasJoker,
                sevenPairs: false);
        }
        else if (TryGetTwelveCardsPayer(winner, out byte twelveCardsPayer))
        {
            _scores.ApplyTwelveCardsContract(
                winnerSeat,
                twelveCardsPayer,
                BaseScorePer(hasJoker, sevenPairs: false),
                hasJoker);
        }
        else
        {
            _scores.ApplySelfDrawn(winnerSeat, hasJoker, sevenPairs: false, kongUpFlower);
        }

        return SettleWinTail(roundNo, bankerSeat, winnerSeat, dealerStreak);
    }

    private byte CompleteRobbingKongWin(
        byte roundNo,
        byte bankerSeat,
        byte winnerSeat,
        byte robbedSeat,
        Tile fourthTile,
        int robbedHandSlot,
        byte dealerStreak)
    {
        PlayerState robbed = _state.Players[robbedSeat];
        PlayerState winner = _state.Players[winnerSeat];
        if ((uint)robbedHandSlot >= (uint)robbed.Hand.Count || robbed.Hand[robbedHandSlot] != fourthTile)
        {
            throw new InvalidOperationException("抢杠结算时被抢的第 4 张不在补杠槽位上。");
        }

        Tile moved = robbed.Hand.RemoveAt(robbedHandSlot);
        winner.Hand.Append(moved);

        bool sevenPairs = _wins.IsSevenPairs(winner.Hand.Items, _joker);
        bool hasJoker = _jokerActive && ContainsTileType(winner.Hand.Items, _joker.Id);
        int basePer = BaseScorePer(hasJoker, sevenPairs);
        _scores.ApplyRobbingKong(winnerSeat, robbedSeat, basePer, sevenPairs);

        return SettleWinTail(roundNo, bankerSeat, winnerSeat, dealerStreak);
    }

    private byte SettleWinTail(byte roundNo, byte bankerSeat, byte winnerSeat, byte dealerStreak)
    {
        if (winnerSeat != bankerSeat && _followingBanker > 0)
        {
            _scores.ApplyFollowingTheBanker(winnerSeat, bankerSeat, _followingBanker);
        }

        if (winnerSeat == bankerSeat)
        {
            int bonus = DealerStreakBonus(dealerStreak);
            if (bonus > 0)
            {
                _scores.ApplyDealerStreak(bankerSeat, bonus);
            }
        }

        if (_horseBonus > 0 && _state.TryRevealHorse(out Tile horse))
        {
            int horseSlot = _state.Revealed.Count - 1;
            _channel.TrySyncReveal(
                ZoneKind.Revealed,
                ZoneId.PublicSeat,
                horseSlot,
                horse,
                RevealReason.Horse,
                privateViewerSeat: null,
                out Tile resolvedHorse);
            byte horseSeat = (byte)(resolvedHorse.Id % GameState.PlayerCount);
            _presentation.OnHorseRevealed(horseSeat, resolvedHorse);
            if (horseSeat == winnerSeat)
            {
                _scores.ApplyHorseBonus(winnerSeat, _horseBonus);
            }
        }

        short[] delta = CopyScores(_scores.RoundDelta);
        ScoreActionType actionType = _scores.RoundActionType;
        _scores.Release();
        WriteBackScores();
        RoundResult result = new(roundNo, bankerSeat, winnerSeat, actionType, delta, CopyScores(_scores.TotalScores));
        _roundResults.Add(result);

        _presentation.OnTilesRevealed(winnerSeat, _state.Players[winnerSeat].Hand.Items);
        _presentation.OnRoundEnded(result);
        return result.WinnerSeat;
    }

    private void CompleteDrawRound(byte roundNo, byte bankerSeat)
    {
        _scores.RollbackRound();
        _scores.Release();
        WriteBackScores();
        RoundResult result = new(
            roundNo,
            bankerSeat,
            RoundResult.NoWinnerSeat,
            ScoreActionType.None,
            new short[GameState.PlayerCount],
            CopyScores(_scores.TotalScores));
        _roundResults.Add(result);

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            _presentation.OnTilesRevealed(seat, _state.Players[seat].Hand.Items);
        }

        _presentation.OnRoundEnded(result);
    }

    private bool TryValidateTurnCommand(
        byte seat,
        bool allowWinAndKong,
        in GameCommand command,
        out CommandVerb verb,
        out ushort slot)
    {
        verb = default;
        slot = 0;

        if (command.Seat != seat)
        {
            return false;
        }

        PlayerState player = _state.Players[seat];
        switch (command.Verb)
        {
            case CommandVerb.Discard:
            {
                if ((uint)command.Slot >= (uint)player.Hand.Count)
                {
                    return false;
                }

                Tile tile = player.Hand[command.Slot];
                if (command.CardId != 0 && command.CardId != tile.Id)
                {
                    return false;
                }

                if (!_verifier.Verify(_state, player, skill: null, card: tile, targetCard: null))
                {
                    return false;
                }

                verb = CommandVerb.Discard;
                slot = (ushort)command.Slot;
                return true;
            }

            case CommandVerb.Win:
            {
                if (!allowWinAndKong || !CanWin(player))
                {
                    return false;
                }

                verb = CommandVerb.Win;
                slot = 0;
                return true;
            }

            case CommandVerb.Kong:
            {
                if (!allowWinAndKong || _state.IsWallEmpty)
                {
                    return false;
                }

                if (!TryResolveSelfKongSlot(player, command.Slot, command.CardId, out int resolvedSlot))
                {
                    return false;
                }

                verb = CommandVerb.Kong;
                slot = (ushort)resolvedSlot;
                return true;
            }

            default:
                return false;
        }
    }

    private static bool TryValidateDiscardResponseCommand(
        byte seat,
        bool canPong,
        bool canKong,
        in GameCommand command,
        out CommandVerb verb)
    {
        verb = default;
        if (command.Seat != seat)
        {
            return false;
        }

        switch (command.Verb)
        {
            case CommandVerb.Pass:
                verb = CommandVerb.Pass;
                return true;
            case CommandVerb.Pong when canPong:
                verb = CommandVerb.Pong;
                return true;
            case CommandVerb.Kong when canKong:
                verb = CommandVerb.Kong;
                return true;
            default:
                return false;
        }
    }

    private static bool TryValidateRobbingKongCommand(
        byte seat,
        in GameCommand command,
        out CommandVerb verb)
    {
        verb = default;
        if (command.Seat != seat)
        {
            return false;
        }

        if (command.Verb is CommandVerb.Win or CommandVerb.Pass)
        {
            verb = command.Verb;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 弃牌响应仲裁：优先级（杠 &gt; 碰）→ 到达批次 arrivalTick 升序 → 座位号升序。
    /// </summary>
    private static ActionAnswerPayload ArbitrateDiscardResponse(
        long decisionId,
        bool[] waiting,
        bool[] answered,
        CommandVerb[] verbs,
        long[] arrivalTicks,
        long authorityTick)
    {
        byte bestSeat = Meld.NoTargetSeat;
        CommandVerb bestVerb = CommandVerb.Pass;
        int bestPriority = 0;
        long bestArrival = long.MaxValue;

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (!waiting[seat] || !answered[seat])
            {
                continue;
            }

            int priority = verbs[seat] switch
            {
                CommandVerb.Kong => 2,
                CommandVerb.Pong => 1,
                _ => 0,
            };
            if (priority == 0)
            {
                continue;
            }

            long arrival = arrivalTicks[seat];
            if (priority > bestPriority
                || (priority == bestPriority && arrival < bestArrival)
                || (priority == bestPriority && arrival == bestArrival && seat < bestSeat))
            {
                bestSeat = seat;
                bestVerb = verbs[seat];
                bestPriority = priority;
                bestArrival = arrival;
            }
        }

        return bestSeat != Meld.NoTargetSeat
            ? new ActionAnswerPayload(decisionId, bestSeat, bestVerb, 0, authorityTick)
            : new ActionAnswerPayload(decisionId, Meld.NoTargetSeat, CommandVerb.Pass, 0, authorityTick);
    }

    /// <summary>
    /// 解析自己回合杠的手牌槽位：
    /// 1. 若显式提供 <paramref name="requestedCardId"/>，按物理牌 id 定位槽位；
    /// 2. 否则若 <paramref name="requestedSlot"/> 指向合法补杠或暗杠牌，直接采用该显式槽位；
    /// 3. 若显式指定了非零 <paramref name="requestedSlot"/> 但该槽位不可杠，拒绝（不静默替换）；
    /// 4. 当未显式指定（slot==0 且 cardId==0）时，按「补杠（手牌升序）→ 暗杠（手牌升序）」解析。
    /// </summary>
    private bool TryResolveSelfKongSlot(PlayerState player, int requestedSlot, ushort requestedCardId, out int resolvedSlot)
    {
        resolvedSlot = -1;
        if (_state.IsWallEmpty)
        {
            return false;
        }

        if (requestedCardId != 0)
        {
            IReadOnlyList<Tile> hand = player.Hand.Items;
            for (int slot = 0; slot < hand.Count; slot++)
            {
                if (hand[slot].Id == requestedCardId)
                {
                    if (IsSupplementKongSlot(player, slot) || FindConcealedKongSlots(player, slot) is not null)
                    {
                        resolvedSlot = slot;
                        return true;
                    }

                    return false;
                }
            }

            return false;
        }

        if (requestedSlot < 0 || requestedSlot >= player.Hand.Count)
        {
            return false;
        }

        if (IsSupplementKongSlot(player, requestedSlot) || FindConcealedKongSlots(player, requestedSlot) is not null)
        {
            resolvedSlot = requestedSlot;
            return true;
        }

        if (requestedSlot != 0)
        {
            return false;
        }

        // 未显式指定槽位（slot == 0）：先按槽位升序找补杠，再按槽位升序找暗杠。
        for (int slot = 0; slot < player.Hand.Count; slot++)
        {
            if (IsSupplementKongSlot(player, slot))
            {
                resolvedSlot = slot;
                return true;
            }
        }

        for (int slot = 0; slot < player.Hand.Count; slot++)
        {
            if (FindConcealedKongSlots(player, slot) is not null)
            {
                resolvedSlot = slot;
                return true;
            }
        }

        return false;
    }

    private bool IsSupplementKongSlot(PlayerState player, int slot)
    {
        if ((uint)slot >= (uint)player.Hand.Count)
        {
            return false;
        }

        Tile tile = player.Hand[slot];
        if (tile.IsUnknown || IsJoker(tile))
        {
            return false;
        }

        return HasPongOfType(player, tile.Type.Id);
    }

    private int[]? FindConcealedKongSlots(PlayerState player, int anchorSlot)
    {
        if ((uint)anchorSlot >= (uint)player.Hand.Count)
        {
            return null;
        }

        Tile tile = player.Hand[anchorSlot];
        if (tile.IsUnknown || IsJoker(tile) || HasPongOfType(player, tile.Type.Id))
        {
            return null;
        }

        return FindHandSlotsOfType(player, tile.Type.Id, 4);
    }

    private static bool HasPongOfType(PlayerState player, ushort typeId)
    {
        IReadOnlyList<Meld> melds = player.Melds;
        for (int index = 0; index < melds.Count; index++)
        {
            Meld meld = melds[index];
            if (meld.Kind == MeldKind.Pong && meld.Tiles.Count > 0 && meld.Tiles[0].Type.Id == typeId)
            {
                return true;
            }
        }

        return false;
    }

    private int[]? FindHandSlotsOfType(PlayerState player, ushort typeId, int requiredCount)
    {
        int[] slots = new int[requiredCount];
        int found = 0;
        IReadOnlyList<Tile> hand = player.Hand.Items;
        for (int slot = 0; slot < hand.Count; slot++)
        {
            Tile tile = hand[slot];
            if (tile.IsUnknown || IsJoker(tile) || tile.Type.Id != typeId)
            {
                continue;
            }

            slots[found++] = slot;
            if (found == requiredCount)
            {
                return slots;
            }
        }

        return null;
    }

    private bool CanWin(PlayerState player) =>
        _verifier.Verify(_state, player, SkillId.SelfDrawnWith7Pairs, card: null, targetCard: null)
        || _verifier.Verify(_state, player, SkillId.SelfDrawn, card: null, targetCard: null);

    private bool CanRobbingKongWin(PlayerState player, Tile fourthTile)
    {
        IReadOnlyList<Tile> hand = player.Hand.Items;
        Tile[] combined = new Tile[hand.Count + 1];
        for (int index = 0; index < hand.Count; index++)
        {
            combined[index] = hand[index];
        }

        combined[hand.Count] = fourthTile;
        return _wins.IsSevenPairs(combined, _joker) || _wins.IsWin(combined, player.Melds, _joker);
    }

    private int FindAutoDiscardSlot(PlayerState player)
    {
        IReadOnlyList<Tile> hand = player.Hand.Items;
        for (int slot = 0; slot < hand.Count; slot++)
        {
            if (_verifier.Verify(_state, player, skill: null, card: hand[slot], targetCard: null))
            {
                return slot;
            }
        }

        throw new InvalidOperationException($"座位 {player.Seat} 没有可自动打出的合法牌。");
    }

    private static int BaseScorePer(bool hasJoker, bool sevenPairs) =>
        (hasJoker ? 2 : 4) * (sevenPairs ? 2 : 1);

    private bool TryGetKongUpFlowerPayer(PlayerState winner, out byte payerSeat)
    {
        payerSeat = Meld.NoTargetSeat;
        if (!_kongFlowerContract || _lastDrawSource != DrawSource.KongExposed)
        {
            return false;
        }

        for (int index = winner.Melds.Count - 1; index >= 0; index--)
        {
            Meld meld = winner.Melds[index];
            if (meld.Kind != MeldKind.KongExposed)
            {
                continue;
            }

            if (meld.TargetSeat >= GameState.PlayerCount)
            {
                return false;
            }

            payerSeat = meld.TargetSeat;
            return true;
        }

        return false;
    }

    private bool TryGetTwelveCardsPayer(PlayerState winner, out byte payerSeat)
    {
        payerSeat = Meld.NoTargetSeat;
        if (!_twelveCardsContract || winner.Melds.Count != GameState.PlayerCount)
        {
            return false;
        }

        foreach (Meld meld in winner.Melds)
        {
            if (!meld.Opened)
            {
                return false;
            }
        }

        Meld fourth = winner.Melds[GameState.PlayerCount - 1];
        if (fourth.TargetSeat >= GameState.PlayerCount)
        {
            return false;
        }

        payerSeat = fourth.TargetSeat;
        return true;
    }

    private int DealerStreakBonus(byte dealerStreak)
    {
        int count = _dealerStreakBonus.Count;
        if (count == 0)
        {
            return 0;
        }

        int index = Math.Min(dealerStreak, count) - 1;
        return index < 0 ? 0 : _dealerStreakBonus[index];
    }

    private static List<Meld> CollectPongs(PlayerState player)
    {
        List<Meld> pongs = [];
        foreach (Meld meld in player.Melds)
        {
            if (meld.Kind == MeldKind.Pong)
            {
                pongs.Add(meld);
            }
        }

        return pongs;
    }

    private static Meld FindUpgradedPong(List<Meld> pongsBefore)
    {
        foreach (Meld pong in pongsBefore)
        {
            if (pong.Kind != MeldKind.Pong)
            {
                return pong;
            }
        }

        throw new InvalidOperationException("补杠后找不到被升级的碰。");
    }

    private void WriteBackScores()
    {
        IReadOnlyList<short> totals = _scores.TotalScores;
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            _state.Players[seat].Score = totals[seat];
        }
    }

    private static bool ContainsTileType(IReadOnlyList<Tile> hand, ushort typeId)
    {
        for (int index = 0; index < hand.Count; index++)
        {
            if (hand[index].Type.Id == typeId)
            {
                return true;
            }
        }

        return false;
    }

    private bool IsJoker(Tile tile) => _jokerActive && tile.Type.Id == _joker.Id;

    private sealed class ActionAnswerBox
    {
        public ActionAnswerPayload Value { get; set; }
    }

    private sealed class SelfKongOutcome
    {
        public bool RobbingKongWon { get; set; }

        public byte WinnerSeat { get; set; } = Meld.NoTargetSeat;
    }

    /// <summary>当前未决决策点的内部跟踪状态，供座位托管切换与重连重置 deadline 使用。</summary>
    private sealed class ActiveDecisionState
    {
        private readonly bool[] _participating;
        private readonly bool[] _answered = new bool[GameState.PlayerCount];

        public ActiveDecisionState(DecisionContext context, bool[] participating)
        {
            Context = context;
            _participating = participating;
        }

        public DecisionContext Context { get; private set; }

        public bool IsPendingForSeat(byte seat) => _participating[seat] && !_answered[seat];

        public void MarkAnswered(byte seat) => _answered[seat] = true;

        public void ResetDeadline(long newDeadlineTick) =>
            Context = Context with { DeadlineTick = newDeadlineTick };
    }
}
