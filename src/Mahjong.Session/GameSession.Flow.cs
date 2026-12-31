using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Session;

/// <summary>
/// 同构会话流程（D25）：单根动作协程推进 8 局，所有随机标量、牌面揭示与决策裁决均经成对
/// <see cref="ISyncChannel"/> API 同步；线性子步骤经 <see cref="ActionState.Run"/> 复用；
/// 自己回合为单一 <see cref="DecisionKind.TurnAction"/>，弃牌与抢杠响应点恒开窗且无候选 0 延迟隐式自动 Pass。
/// </summary>
public sealed partial class GameSession
{
    private long _syncedValue;
    private int _syncedSlot;
    private Tile _syncedTile;
    private ActionAnswerPayload _syncedAnswer;
    private byte _settledNextBanker;

    /// <summary>权威端取调度器逻辑 tick；镜像端取同步通道最近消费的权威逻辑 tick，绝不依赖本地步数。</summary>
    private long LogicalTick => _channel.IsAuthority ? _scheduler.Tick : _channel.CurrentAuthorityTick;

    private IEnumerator<ActionState> RunGameLoop()
    {
        byte bankerSeat = 0;
        byte dealerStreak = 1;

        for (byte roundNo = 1; roundNo <= _rules.TotalRounds; roundNo++)
        {
            if (roundNo == 1)
            {
                long authorityBanker = _channel.IsAuthority
                    ? _rng!.NextUInt() % GameState.PlayerCount
                    : 0;
                yield return SyncValue(SyncTag.Banker, authorityBanker);
                bankerSeat = (byte)_syncedValue;
            }

            _state.RoundNo = roundNo;
            if (_rules.Joker.Mode == JokerMode.FixedType && _rules.Joker.Type.HasValue)
            {
                ApplyRoundJoker(_rules.Joker.Type.GetValueOrDefault(), indicator: null);
            }
            else
            {
                ApplyRoundJoker(default, indicator: null);
            }

            DealRound(bankerSeat);
            ResetTableCues();
            _recorder?.OnRoundStarted(roundNo, LogicalTick);
            _presentation.OnRoundStarted(roundNo, bankerSeat, (ushort)_state.Wall.Count, dealerStreak);

            // 发牌私有揭示：四座各自 13 张，仅对目标座位与全景流可见。
            for (byte seatIndex = 0; seatIndex < GameState.PlayerCount; seatIndex++)
            {
                yield return ActionState.Run(RevealAllHandSlots(seatIndex, RevealReason.Deal, privateViewerSeat: seatIndex));
                _presentation.OnDealt(seatIndex, _state.Players[seatIndex].Hand.Items);
            }

            // 翻鬼模式：四家起手 13 张揭示完毕后、庄家摸第 14 张前，翻 1 张指示牌移入公共揭示区 Revealed[0]。
            if (_rules.Joker.Mode == JokerMode.FlipIndicator && _state.TryFlipJokerIndicator(out Tile indicator))
            {
                int indicatorSlot = _state.Revealed.Count - 1;
                yield return SyncReveal(ZoneKind.Revealed, ZoneId.PublicSeat, indicatorSlot, indicator, RevealReason.JokerIndicator, privateViewerSeat: null);
                Tile resolvedIndicator = _syncedTile;
                ApplyRoundJoker(MatchRules.ResolveFlippedJoker(resolvedIndicator.Type), resolvedIndicator);
            }

            byte seat = bankerSeat;
            _presentation.OnTurnStarted(seat, LogicalTick + _config.TurnTimeoutTicks);
            yield return ActionState.Run(DrawAndReveal(seat, fromTail: false, RevealReason.Draw, DrawSource.Normal));
            bool hasDrawn = true;
            bool firstRoundTracking = true;
            int firstRoundDiscardCount = 0;
            ushort firstRoundTileTypeId = 0;

            while (true)
            {
                PlayerState player = _state.Players[seat];

                // A. 单一回合决策点 AskTurnAction(seat)
                yield return ActionState.Run(AskTurnAction(seat, allowWinAndKong: hasDrawn));
                ActionAnswerPayload turnAnswer = _syncedAnswer;

                if (turnAnswer.Verb == CommandVerb.Win)
                {
                    for (byte revealSeat = 0; revealSeat < GameState.PlayerCount; revealSeat++)
                    {
                        yield return ActionState.Run(RevealAllHandSlots(revealSeat, RevealReason.Showdown, privateViewerSeat: null));
                    }

                    yield return ActionState.Run(CompleteSelfDrawnWin(roundNo, bankerSeat, seat, dealerStreak));
                    dealerStreak = seat == bankerSeat ? (byte)(dealerStreak + 1) : (byte)1;
                    bankerSeat = _settledNextBanker;
                    break;
                }

                if (turnAnswer.Verb == CommandVerb.Kong)
                {
                    firstRoundTracking = false;
                    SelfKongOutcome kongOutcome = new();
                    yield return ActionState.Run(ExecuteSelfKong(seat, turnAnswer.Slot, roundNo, bankerSeat, dealerStreak, kongOutcome));
                    if (kongOutcome.RobbingKongWon)
                    {
                        dealerStreak = kongOutcome.WinnerSeat == bankerSeat ? (byte)(dealerStreak + 1) : (byte)1;
                        bankerSeat = kongOutcome.WinnerSeat;
                        break;
                    }

                    hasDrawn = true;
                    continue;
                }

                // Discard：先公开揭示手牌槽位，再执行出牌
                int discardSlot = turnAnswer.Slot;
                yield return SyncReveal(ZoneKind.Hand, seat, discardSlot, player.Hand[discardSlot], RevealReason.Discard, privateViewerSeat: null);
                Tile resolvedDiscard = _syncedTile;
                _state.Discard(seat, discardSlot);
                _lastDrawSource = DrawSource.Normal;
                NoteDiscarded(seat, resolvedDiscard);
                _presentation.OnDiscarded(seat, player.Discards.Count - 1, resolvedDiscard);
                hasDrawn = false;

                if (firstRoundTracking)
                {
                    if (firstRoundDiscardCount == 0)
                    {
                        firstRoundTileTypeId = resolvedDiscard.Type.Id;
                        firstRoundDiscardCount = 1;
                    }
                    else if (resolvedDiscard.Type.Id == firstRoundTileTypeId)
                    {
                        firstRoundDiscardCount++;
                    }
                    else
                    {
                        firstRoundTracking = false;
                    }
                }

                // B. 弃牌响应点：恒开窗 + 服务端隐式自动 Pass（无候选时 0 延迟产出 Pass）
                yield return ActionState.Run(AskDiscardResponse(seat, resolvedDiscard));
                ActionAnswerPayload responseAnswer = _syncedAnswer;

                if (responseAnswer.Verb is CommandVerb.Pong or CommandVerb.Kong)
                {
                    firstRoundTracking = false;
                    byte responderSeat = responseAnswer.Seat;
                    SkillId skill = responseAnswer.Verb == CommandVerb.Kong ? SkillId.Kong : SkillId.Pong;
                    yield return ActionState.Run(CommitResponseSkill(responderSeat, skill, resolvedDiscard, seat));
                    seat = responderSeat;
                    hasDrawn = skill == SkillId.Kong;
                    continue;
                }

                if (firstRoundTracking && firstRoundDiscardCount == GameState.PlayerCount)
                {
                    _scores.ApplyFirstRoundFollowDiscard(bankerSeat, amount: 1);
                    _presentation.OnFirstRoundFollowDiscard(bankerSeat);
                    firstRoundTracking = false;
                }

                // C. 无人响应：墙空即流局，否则下家摸牌开始新回合
                byte nextSeat = (byte)((seat + 1) % GameState.PlayerCount);
                if (_state.IsWallEmpty)
                {
                    for (byte revealSeat = 0; revealSeat < GameState.PlayerCount; revealSeat++)
                    {
                        yield return ActionState.Run(RevealAllHandSlots(revealSeat, RevealReason.Showdown, privateViewerSeat: null));
                    }

                    CompleteDrawRound(roundNo, bankerSeat);
                    break;
                }

                _state.CurrentSeat = nextSeat;
                seat = nextSeat;
                _presentation.OnTurnStarted(seat, LogicalTick + _config.TurnTimeoutTicks);
                yield return ActionState.Run(DrawAndReveal(seat, fromTail: false, RevealReason.Draw, DrawSource.Normal));
                hasDrawn = true;
            }

            if (roundNo < _rules.TotalRounds && _config.RoundContinueTimeoutTicks != 0)
            {
                yield return ActionState.Run(AskRoundContinue());
            }
        }

        short[] totals = CopyScores(_scores.TotalScores);
        if (_channel.IsAuthority)
        {
            MarkAllSeatsOffline();
        }

        yield return SyncValue(SyncTag.ReplaySeed, unchecked((long)_replaySeed));
        _resolvedReplaySeed = unchecked((ulong)_syncedValue);

        _presentation.OnGameEnded(totals, RoundRanking.Rank(totals), _replayId);
        if (_channel.IsAuthority && _recorder is not null)
        {
            _recorder.Complete(StateHash.ComputePublicView(_state, SyncStreamViewer.PanoramaSeat));
        }

        _gameOver = true;
        yield return ActionState.Complete();
    }

    // ------------------------------------------------------------------ 同步原语（就绪时同拍继续，未就绪自动挂起）

    /// <summary>允许不对称点 ①（RNG 与洗牌）：权威端按当前牌池洗牌发真牌，镜像端按同张数发未知占位牌。</summary>
    private void DealRound(byte bankerSeat)
    {
        if (_channel.IsAuthority)
        {
            _state.Deal(_rng!, bankerSeat, _deckTileIds);
        }
        else
        {
            _state.DealUnknown(bankerSeat, _deckTileIds.Length);
        }
    }

    /// <summary>切换本局生效的鬼牌与（翻鬼模式下的）指示牌，并同步重建校验器与碰/杠技能。</summary>
    private void ApplyRoundJoker(TileType joker, Tile? indicator)
    {
        _joker = joker;
        _jokerActive = IsJokerActive(joker);
        _jokerIndicator = indicator;
        _verifier = new CardAndSkillVerifier(_wins, joker);
        _pongSkill = new PongSkill(joker);
        _kongSkill = new KongSkill(joker);
    }

    private ActionState SyncValue(SyncTag tag, long authorityValue) =>
        ActionState.WaitUntil(() => _channel.TrySyncValue(tag, authorityValue, out _syncedValue));

    private ActionState SyncReveal(
        ZoneKind zone,
        byte seat,
        int slot,
        Tile authorityTile,
        RevealReason reason,
        byte? privateViewerSeat) =>
        ActionState.WaitUntil(() =>
        {
            if (!_channel.TrySyncReveal(zone, seat, slot, authorityTile, reason, privateViewerSeat, out _syncedTile))
            {
                return false;
            }

            if (!_syncedTile.IsUnknown)
            {
                ResolveZone(zone, seat).RevealAt(slot, _syncedTile);
            }

            return true;
        });

    private ActionState SyncRevealWithSlot(
        ZoneKind zone,
        byte seat,
        int authoritySlot,
        Tile authorityTile,
        RevealReason reason) =>
        ActionState.WaitUntil(() =>
        {
            if (!_channel.TrySyncRevealWithSlot(zone, seat, authoritySlot, authorityTile, reason, out _syncedSlot, out _syncedTile))
            {
                return false;
            }

            ResolveZone(zone, seat).RevealAt(_syncedSlot, _syncedTile);
            return true;
        });

    private ActionState SyncAnswer(long decisionId, ActionAnswerPayload? authorityAnswer) =>
        ActionState.WaitUntil(() => _channel.TrySyncAnswer(decisionId, authorityAnswer, out _syncedAnswer));

    private void RecordDecisionTrace(long decisionId, DecisionKind kind) =>
        _traceRecorder?.Record(new DecisionTraceEntry(
            decisionId,
            kind,
            _syncedAnswer.Verb,
            _syncedAnswer.Seat,
            _state.RoundNo));

    private TileZone ResolveZone(ZoneKind zone, byte seat) => zone switch
    {
        ZoneKind.Hand => _state.Players[seat].Hand,
        ZoneKind.Discard => _state.Players[seat].Discards,
        ZoneKind.Revealed => _state.Revealed,
        ZoneKind.Wall => _state.Wall,
        _ => throw new ArgumentOutOfRangeException(nameof(zone), zone, "不支持揭示目标牌区。"),
    };

    // ------------------------------------------------------------------ 高频业务子步骤

    /// <summary>摸牌（墙头或墙尾）→ 私有揭示 → 通知表现层。</summary>
    private IEnumerator<ActionState> DrawAndReveal(byte seat, bool fromTail, RevealReason reason, DrawSource drawSource)
    {
        Tile drawn = fromTail ? _state.DrawFromTail(seat) : _state.DrawFromWall(seat);
        _lastDrawSource = drawSource;
        int drawnSlot = _state.Players[seat].Hand.Count - 1;

        yield return SyncReveal(ZoneKind.Hand, seat, drawnSlot, drawn, reason, privateViewerSeat: seat);
        NoteDrew(seat, _syncedTile);
        _presentation.OnDrew(seat, _syncedTile, (ushort)_state.Wall.Count);
    }

    /// <summary>按槽位顺序揭示指定座位的全部手牌（发牌私有揭示或胡牌/流局公开摊牌）。</summary>
    private IEnumerator<ActionState> RevealAllHandSlots(byte seat, RevealReason reason, byte? privateViewerSeat)
    {
        PlayerState player = _state.Players[seat];
        for (int slot = 0; slot < player.Hand.Count; slot++)
        {
            yield return SyncReveal(ZoneKind.Hand, seat, slot, player.Hand[slot], reason, privateViewerSeat);
        }
    }

    // ------------------------------------------------------------------ 决策点子步骤

    /// <summary>
    /// 单一回合决策点：合并自摸/七对、暗杠/补杠与出牌为 <see cref="DecisionKind.TurnAction"/>。
    /// 权威端在 <c>deadlineTick</c> 按手牌槽位升序自动出牌；镜像端绝不本地超时，仅消费权威答案。
    /// </summary>
    private IEnumerator<ActionState> AskTurnAction(byte seat, bool allowWinAndKong)
    {
        long decisionId = ++_decisionId;
        long startTick = LogicalTick;
        long deadlineTick = startTick + _config.TurnTimeoutTicks;
        DecisionContext context = new(decisionId, DecisionKind.TurnAction, startTick, deadlineTick, TargetTile: null, AllowWinAndKong: allowWinAndKong);

        bool[] participating = new bool[GameState.PlayerCount];
        participating[seat] = true;
        ActiveDecisionState active = new(context, participating);
        _activeDecision = active;

        _activeProxies[seat].BeginDecision(in context, _state, _verifier);

        ActionAnswerPayload? authorityAnswer = null;
        if (_channel.IsAuthority)
        {
            while (true)
            {
                if (_activeProxies[seat].TryPollSubmission(decisionId, out GameCommand cmd)
                    && TryValidateTurnCommand(seat, allowWinAndKong, cmd, out CommandVerb verb, out ushort slot))
                {
                    authorityAnswer = new ActionAnswerPayload(decisionId, seat, verb, slot, _scheduler.Tick);
                    break;
                }

                if (_scheduler.Tick >= active.Context.DeadlineTick)
                {
                    int autoSlot = FindAutoDiscardSlot(_state.Players[seat]);
                    authorityAnswer = new ActionAnswerPayload(decisionId, seat, CommandVerb.Discard, (ushort)autoSlot, _scheduler.Tick);
                    break;
                }

                yield return ActionState.WaitTicks(1);
            }
        }

        yield return SyncAnswer(decisionId, authorityAnswer);
        _activeDecision = null;
        _activeProxies[seat].EndDecision(decisionId);
        RecordDecisionTrace(decisionId, DecisionKind.TurnAction);
    }

    /// <summary>
    /// 弃牌并发响应点（恒开窗 + 服务端隐式自动 Pass）：
    /// 权威端无候选时当拍 0 额外 tick 直出 Pass，有候选时轮询并按「杠 &gt; 碰 → arrivalSeq → 座位升序」裁决；
    /// 镜像端仅通知本座代理本地预校验并等待权威答案，绝不本地超时。
    /// </summary>
    private IEnumerator<ActionState> AskDiscardResponse(byte discarderSeat, Tile discard)
    {
        long decisionId = ++_decisionId;
        long startTick = LogicalTick;
        long deadlineTick = startTick + _config.ResponseTimeoutTicks;
        DecisionContext context = new(decisionId, DecisionKind.DiscardResponse, startTick, deadlineTick, discard);

        bool[] notifiedSeats = new bool[GameState.PlayerCount];
        ActionAnswerPayload? authorityAnswer = null;

        if (_channel.IsAuthority)
        {
            bool[] canPong = new bool[GameState.PlayerCount];
            bool[] canKong = new bool[GameState.PlayerCount];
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
                    notifiedSeats[seat] = true;
                    waitingCount++;
                }
            }

            if (waitingCount == 0)
            {
                authorityAnswer = new ActionAnswerPayload(decisionId, Meld.NoTargetSeat, CommandVerb.Pass, 0, _scheduler.Tick);
            }
            else
            {
                ActiveDecisionState active = new(context, notifiedSeats);
                _activeDecision = active;

                for (byte seat = 0; seat < GameState.PlayerCount; seat++)
                {
                    if (notifiedSeats[seat])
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
                        if (!notifiedSeats[seat] || answered[seat])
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

                    yield return ActionState.WaitTicks(1);
                }

                authorityAnswer = ArbitrateDiscardResponse(decisionId, notifiedSeats, answered, verbs, arrivalTicks, _scheduler.Tick);
            }
        }
        else
        {
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                if (seat != discarderSeat)
                {
                    notifiedSeats[seat] = true;
                }
            }

            _activeDecision = new ActiveDecisionState(context, notifiedSeats);
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                if (notifiedSeats[seat])
                {
                    _activeProxies[seat].BeginDecision(in context, _state, _verifier);
                }
            }
        }

        yield return SyncAnswer(decisionId, authorityAnswer);
        _activeDecision = null;
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (notifiedSeats[seat])
            {
                _activeProxies[seat].EndDecision(decisionId);
            }
        }

        RecordDecisionTrace(decisionId, DecisionKind.DiscardResponse);
    }

    /// <summary>
    /// 局间确认停顿点（D26）：第 1–7 局 <see cref="IPresentationSink.OnRoundEnded"/> 后按配置停顿等待真人确认。
    /// 权威端仅等待当前处于 <see cref="SeatState.Online"/> 或 <see cref="SeatState.Grace"/> 的真人座提交 <see cref="CommandVerb.Pass"/>
    /// （托管 Bot 与离线座不阻塞；中途转托管立即释放）；镜像端等待权威 <c>ActionAnswer</c>。
    /// </summary>
    private IEnumerator<ActionState> AskRoundContinue()
    {
        long decisionId = ++_decisionId;
        long startTick = LogicalTick;
        long deadlineTick = _config.RoundContinueTimeoutTicks < 0
            ? long.MaxValue
            : startTick + _config.RoundContinueTimeoutTicks;
        DecisionContext context = new(decisionId, DecisionKind.RoundContinue, startTick, deadlineTick, TargetTile: null);

        bool[] notifiedSeats = new bool[GameState.PlayerCount];
        ActionAnswerPayload? authorityAnswer = null;

        if (_channel.IsAuthority)
        {
            bool[] answered = new bool[GameState.PlayerCount];
            bool[] submittedPass = new bool[GameState.PlayerCount];
            int waitingCount = 0;
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                if (_humanSeats[seat] && _seatStates[seat].State is SeatState.Online or SeatState.Grace)
                {
                    notifiedSeats[seat] = true;
                    waitingCount++;
                }
            }

            if (waitingCount == 0)
            {
                authorityAnswer = new ActionAnswerPayload(decisionId, Meld.NoTargetSeat, CommandVerb.Pass, 0, _scheduler.Tick);
            }
            else
            {
                ActiveDecisionState active = new(context, notifiedSeats);
                _activeDecision = active;

                for (byte seat = 0; seat < GameState.PlayerCount; seat++)
                {
                    if (notifiedSeats[seat])
                    {
                        _activeProxies[seat].BeginDecision(in context, _state, _verifier);
                    }
                }

                PublishRoundContinueMasks(notifiedSeats, answered, submittedPass);

                while (true)
                {
                    bool anyPending = false;
                    for (byte seat = 0; seat < GameState.PlayerCount; seat++)
                    {
                        if (!notifiedSeats[seat] || answered[seat])
                        {
                            continue;
                        }

                        if (_seatStates[seat].State is not (SeatState.Online or SeatState.Grace))
                        {
                            answered[seat] = true;
                            active.MarkAnswered(seat);
                            continue;
                        }

                        if (_activeProxies[seat].TryPollSubmission(decisionId, out GameCommand cmd)
                            && cmd.Seat == seat
                            && cmd.Verb == CommandVerb.Pass)
                        {
                            answered[seat] = true;
                            submittedPass[seat] = true;
                            active.MarkAnswered(seat);
                            continue;
                        }

                        anyPending = true;
                    }

                    PublishRoundContinueMasks(notifiedSeats, answered, submittedPass);

                    if (!anyPending || _scheduler.Tick >= active.Context.DeadlineTick)
                    {
                        break;
                    }

                    yield return ActionState.WaitTicks(1);
                }

                authorityAnswer = new ActionAnswerPayload(decisionId, Meld.NoTargetSeat, CommandVerb.Pass, 0, _scheduler.Tick);
            }
        }
        else
        {
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                notifiedSeats[seat] = true;
            }

            _activeDecision = new ActiveDecisionState(context, notifiedSeats);
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                _activeProxies[seat].BeginDecision(in context, _state, _verifier);
            }
        }

        yield return SyncAnswer(decisionId, authorityAnswer);
        _activeDecision = null;
        if (_channel.IsAuthority)
        {
            SetRoundContinueState(0, 0);
        }

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (notifiedSeats[seat])
            {
                _activeProxies[seat].EndDecision(decisionId);
            }
        }

        RecordDecisionTrace(decisionId, DecisionKind.RoundContinue);
    }

    private void PublishRoundContinueMasks(bool[] notifiedSeats, bool[] answered, bool[] submittedPass)
    {
        byte pendingMask = 0;
        byte readyMask = 0;
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (!notifiedSeats[seat])
            {
                continue;
            }

            bool seatActive = _seatStates[seat].State is SeatState.Online or SeatState.Grace;
            if (!seatActive)
            {
                continue;
            }

            if (submittedPass[seat])
            {
                readyMask |= (byte)(1 << seat);
            }
            else if (!answered[seat])
            {
                pendingMask |= (byte)(1 << seat);
            }
        }

        SetRoundContinueState(pendingMask, readyMask);
    }

    private void SetRoundContinueState(byte pendingMask, byte readyMask)
    {
        var next = (pendingMask, readyMask);
        if (CurrentRoundContinueState == next)
        {
            return;
        }

        CurrentRoundContinueState = next;
        RoundContinueStateChanged?.Invoke(pendingMask, readyMask);
    }

    /// <summary>
    /// 补杠抢杠并发响应点（恒开窗 + 服务端隐式自动 Pass）：
    /// 权威端无候选时当拍 0 额外 tick 直出 Pass，有候选时等待提交或超时，已提交 Win 中座位号最小者胜出；
    /// 镜像端仅通知本座代理并等待权威答案，绝不本地超时。
    /// </summary>
    private IEnumerator<ActionState> AskRobbingKongResponse(byte kongSeat, Tile fourthTile)
    {
        long decisionId = ++_decisionId;
        long startTick = LogicalTick;
        long deadlineTick = startTick + _config.ResponseTimeoutTicks;
        DecisionContext context = new(decisionId, DecisionKind.RobbingKongResponse, startTick, deadlineTick, fourthTile);

        bool[] notifiedSeats = new bool[GameState.PlayerCount];
        ActionAnswerPayload? authorityAnswer = null;

        if (_channel.IsAuthority)
        {
            int waitingCount = 0;
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                if (seat == kongSeat)
                {
                    continue;
                }

                if (CanRobbingKongWin(_state.Players[seat], fourthTile))
                {
                    notifiedSeats[seat] = true;
                    waitingCount++;
                }
            }

            if (waitingCount == 0)
            {
                authorityAnswer = new ActionAnswerPayload(decisionId, Meld.NoTargetSeat, CommandVerb.Pass, 0, _scheduler.Tick);
            }
            else
            {
                ActiveDecisionState active = new(context, notifiedSeats);
                _activeDecision = active;

                for (byte seat = 0; seat < GameState.PlayerCount; seat++)
                {
                    if (notifiedSeats[seat])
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
                        if (!notifiedSeats[seat] || answered[seat])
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

                    yield return ActionState.WaitTicks(1);
                }

                byte winnerSeat = Meld.NoTargetSeat;
                for (byte seat = 0; seat < GameState.PlayerCount; seat++)
                {
                    if (notifiedSeats[seat] && answered[seat] && verbs[seat] == CommandVerb.Win)
                    {
                        winnerSeat = seat;
                        break;
                    }
                }

                authorityAnswer = winnerSeat != Meld.NoTargetSeat
                    ? new ActionAnswerPayload(decisionId, winnerSeat, CommandVerb.Win, 0, _scheduler.Tick)
                    : new ActionAnswerPayload(decisionId, Meld.NoTargetSeat, CommandVerb.Pass, 0, _scheduler.Tick);
            }
        }
        else
        {
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                if (seat != kongSeat)
                {
                    notifiedSeats[seat] = true;
                }
            }

            _activeDecision = new ActiveDecisionState(context, notifiedSeats);
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                if (notifiedSeats[seat])
                {
                    _activeProxies[seat].BeginDecision(in context, _state, _verifier);
                }
            }
        }

        yield return SyncAnswer(decisionId, authorityAnswer);
        _activeDecision = null;
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (notifiedSeats[seat])
            {
                _activeProxies[seat].EndDecision(decisionId);
            }
        }

        RecordDecisionTrace(decisionId, DecisionKind.RobbingKongResponse);
    }

    // ------------------------------------------------------------------ 副露与结算子步骤

    /// <summary>
    /// 执行自己回合的杠（补杠或暗杠）：
    /// 先按 <paramref name="answerSlot"/> 公开揭示锚点槽位，使全部镜像基于公开副露区分补杠与暗杠；
    /// 补杠进入抢杠响应点后调 <see cref="KongSkill.CommitSupplementAt"/> 显式升级对应碰并私密揭示补牌；
    /// 暗杠通过 <see cref="SyncRevealWithSlot"/> 公开揭示其余 3 张手牌后声明暗杠并私密揭示补牌。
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

        yield return SyncReveal(ZoneKind.Hand, seat, slot, player.Hand[slot], RevealReason.MeldMaterial, privateViewerSeat: null);
        Tile resolvedAnchor = _syncedTile;

        if (IsSupplementKongSlot(player, slot))
        {
            NoteSupplementKongDeclared(seat, resolvedAnchor);
            _presentation.OnSupplementKongDeclared(seat, resolvedAnchor);
            if (_robbingKong)
            {
                yield return ActionState.Run(AskRobbingKongResponse(seat, resolvedAnchor));
                ActionAnswerPayload robAnswer = _syncedAnswer;
                if (robAnswer.Verb == CommandVerb.Win)
                {
                    byte winnerSeat = robAnswer.Seat;
                    for (byte revealSeat = 0; revealSeat < GameState.PlayerCount; revealSeat++)
                    {
                        yield return ActionState.Run(RevealAllHandSlots(revealSeat, RevealReason.Showdown, privateViewerSeat: null));
                    }

                    outcome.RobbingKongWon = true;
                    outcome.WinnerSeat = winnerSeat;
                    yield return ActionState.Run(CompleteRobbingKongWin(roundNo, bankerSeat, winnerSeat, seat, resolvedAnchor, slot, dealerStreak));
                    yield break;
                }
            }

            List<Meld> pongsBefore = CollectPongs(player);
            _kongSkill.CommitSupplementAt(_state, player, slot);
            Meld upgraded = FindUpgradedPong(pongsBefore);

            NoteMeld(seat, MeldKind.KongSupplement, upgraded.Tiles, Meld.NoTargetSeat);
            _presentation.OnMeld(seat, MeldKind.KongSupplement, upgraded.Tiles, Meld.NoTargetSeat);
            _scores.ApplyKong(seat, MeldKind.KongSupplement);

            int supplementSlot = player.Hand.Count - 1;
            _lastDrawSource = DrawSource.KongSupplement;
            yield return SyncReveal(ZoneKind.Hand, seat, supplementSlot, player.Hand[supplementSlot], RevealReason.KongDraw, privateViewerSeat: seat);
            NoteDrew(seat, _syncedTile);
            _presentation.OnDrew(seat, _syncedTile, (ushort)_state.Wall.Count);
            yield break;
        }

        // 暗杠：锚点槽位已揭示，公开揭示其余 3 张同牌种手牌槽位，再声明暗杠并私密揭示补牌。
        int[]? remainingAuthoritySlots = null;
        if (_channel.IsAuthority)
        {
            int[] fullSlots = FindConcealedKongSlots(player, slot)
                ?? throw new InvalidOperationException($"座位 {seat} 在槽位 {slot} 无法构成暗杠或补杠。");
            remainingAuthoritySlots = new int[3];
            int pos = 0;
            for (int index = 0; index < fullSlots.Length; index++)
            {
                if (fullSlots[index] != slot)
                {
                    remainingAuthoritySlots[pos++] = fullSlots[index];
                }
            }
        }

        int[] concealedSlots = new int[4];
        concealedSlots[0] = slot;
        for (int index = 0; index < 3; index++)
        {
            int authoritySlot = remainingAuthoritySlots is not null ? remainingAuthoritySlots[index] : 0;
            Tile authorityTile = remainingAuthoritySlots is not null ? player.Hand[authoritySlot] : Tile.Unknown;
            yield return SyncRevealWithSlot(ZoneKind.Hand, seat, authoritySlot, authorityTile, RevealReason.MeldMaterial);
            concealedSlots[index + 1] = _syncedSlot;
        }

        Array.Sort(concealedSlots);
        Meld concealedMeld = _state.DeclareMeld(seat, MeldKind.KongConcealed, concealedSlots, Meld.NoTargetSeat, null);
        _state.CurrentSeat = seat;
        NoteMeld(seat, MeldKind.KongConcealed, concealedMeld.Tiles, Meld.NoTargetSeat);
        _presentation.OnMeld(seat, MeldKind.KongConcealed, concealedMeld.Tiles, Meld.NoTargetSeat);
        _scores.ApplyKong(seat, MeldKind.KongConcealed);

        yield return ActionState.Run(DrawAndReveal(seat, fromTail: true, RevealReason.KongDraw, DrawSource.KongConcealed));
    }

    /// <summary>响应窗口胜者提交碰或明杠：先通过 <see cref="SyncRevealWithSlot"/> 公开揭示参与副露的手牌材料，再执行 Commit。</summary>
    private IEnumerator<ActionState> CommitResponseSkill(
        byte winnerSeat,
        SkillId skill,
        Tile discard,
        byte discarderSeat)
    {
        PlayerState player = _state.Players[winnerSeat];
        int required = skill == SkillId.Kong ? 3 : 2;
        int[]? authoritySlots = _channel.IsAuthority
            ? FindHandSlotsOfType(player, discard.Type.Id, required)
                ?? throw new InvalidOperationException($"响应窗口胜者座位 {winnerSeat} 缺少 {required} 张匹配手牌。")
            : null;

        for (int index = 0; index < required; index++)
        {
            int authoritySlot = authoritySlots is not null ? authoritySlots[index] : 0;
            Tile authorityTile = authoritySlots is not null ? player.Hand[authoritySlot] : Tile.Unknown;
            yield return SyncRevealWithSlot(ZoneKind.Hand, winnerSeat, authoritySlot, authorityTile, RevealReason.MeldMaterial);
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
        NoteMeld(winnerSeat, kind, meld.Tiles, discarderSeat);
        _presentation.OnMeld(winnerSeat, kind, meld.Tiles, discarderSeat);
        if (TryGetTwelveCardsPayer(player, out byte twelveCardsPayer))
        {
            _presentation.OnTwelveCardsContractArmed(winnerSeat, twelveCardsPayer);
        }

        if (kind == MeldKind.KongExposed)
        {
            _scores.ApplyKong(winnerSeat, kind, discarderSeat);
            int supplementSlot = player.Hand.Count - 1;
            _lastDrawSource = DrawSource.KongExposed;
            yield return SyncReveal(ZoneKind.Hand, winnerSeat, supplementSlot, player.Hand[supplementSlot], RevealReason.KongDraw, privateViewerSeat: winnerSeat);
            NoteDrew(winnerSeat, _syncedTile);
            _presentation.OnDrew(winnerSeat, _syncedTile, (ushort)_state.Wall.Count);
        }
        else
        {
            _lastDrawSource = DrawSource.Normal;
        }
    }

    private IEnumerator<ActionState> CompleteSelfDrawnWin(byte roundNo, byte bankerSeat, byte winnerSeat, byte dealerStreak)
    {
        PlayerState winner = _state.Players[winnerSeat];
        bool thirteenOrphans = _wins.IsThirteenOrphans(winner.Hand.Items, _joker);
        bool sevenPairs = !thirteenOrphans && _wins.IsSevenPairs(winner.Hand.Items, _joker);
        bool standard = !thirteenOrphans && !sevenPairs && _wins.IsWin(winner.Hand.Items, winner.Melds, _joker);
        if (!thirteenOrphans && !sevenPairs && !standard)
        {
            throw new InvalidOperationException("自摸结算时手牌不是合法胡牌。");
        }

        bool hasJoker = _jokerActive && ContainsTileType(winner.Hand.Items, _joker.Id);
        bool kongUpFlower = _lastDrawSource != DrawSource.Normal;

        if (thirteenOrphans)
        {
            _scores.ApplyThirteenOrphansSelfDrawn(winnerSeat, hasJoker);
        }
        else if (sevenPairs)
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

        yield return ActionState.Run(SettleWinTail(roundNo, bankerSeat, winnerSeat, dealerStreak));
    }

    private IEnumerator<ActionState> CompleteRobbingKongWin(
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

        bool thirteenOrphans = _wins.IsThirteenOrphans(winner.Hand.Items, _joker);
        bool sevenPairs = !thirteenOrphans && _wins.IsSevenPairs(winner.Hand.Items, _joker);
        bool hasJoker = _jokerActive && ContainsTileType(winner.Hand.Items, _joker.Id);
        int basePer = BaseScorePer(hasJoker, sevenPairs, thirteenOrphans);
        _scores.ApplyRobbingKong(winnerSeat, robbedSeat, basePer, sevenPairs, thirteenOrphans);

        yield return ActionState.Run(SettleWinTail(roundNo, bankerSeat, winnerSeat, dealerStreak));
    }

    private IEnumerator<ActionState> SettleWinTail(byte roundNo, byte bankerSeat, byte winnerSeat, byte dealerStreak)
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

        if (_horseBonus > 0 && _horseCount > 0)
        {
            for (int horseIndex = 0; horseIndex < _horseCount; horseIndex++)
            {
                if (!_state.TryRevealHorse(out Tile horse))
                {
                    break;
                }

                int horseSlot = _state.Revealed.Count - 1;
                yield return SyncReveal(ZoneKind.Revealed, ZoneId.PublicSeat, horseSlot, horse, RevealReason.Horse, privateViewerSeat: null);
                Tile resolvedHorse = _syncedTile;
                byte horseSeat = IsJoker(resolvedHorse)
                    ? winnerSeat
                    : (byte)((bankerSeat + (resolvedHorse.Type.Rank - 1)) % GameState.PlayerCount);
                NoteHorseRevealed(horseSeat, resolvedHorse);
                _presentation.OnHorseRevealed(horseSeat, resolvedHorse);
                if (horseSeat == winnerSeat)
                {
                    _scores.ApplyHorseBonus(winnerSeat, _horseBonus);
                }
            }
        }

        short[] delta = CopyScores(_scores.RoundDelta);
        ScoreActionType actionType = _scores.RoundActionType;
        ScoreActionType[] seatActionTypes = CopyActionTypes(_scores.SeatActionTypes);
        _scores.Release();
        WriteBackScores();
        RoundResult result = new(roundNo, bankerSeat, winnerSeat, actionType, delta, CopyScores(_scores.TotalScores), seatActionTypes);
        _roundResults.Add(result);

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            _presentation.OnTilesRevealed(seat, _state.Players[seat].Hand.Items);
        }

        _recorder?.OnRoundEnded(result);
        NoteRoundEnded();
        _presentation.OnRoundEnded(result);
        _settledNextBanker = result.WinnerSeat;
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

        _recorder?.OnRoundEnded(result);
        NoteRoundEnded();
        _presentation.OnRoundEnded(result);
    }

    // ------------------------------------------------------------------ 校验与仲裁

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

    /// <summary>弃牌响应仲裁：优先级（杠 &gt; 碰）→ 到达批次 arrivalTick 升序 → 座位号升序。</summary>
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
                    if (IsSupplementKongSlot(player, slot))
                    {
                        resolvedSlot = slot;
                        return true;
                    }

                    if (FindConcealedKongSlots(player, slot) is int[] concealedByCard)
                    {
                        resolvedSlot = concealedByCard[0];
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

        if (IsSupplementKongSlot(player, requestedSlot))
        {
            resolvedSlot = requestedSlot;
            return true;
        }

        if (FindConcealedKongSlots(player, requestedSlot) is int[] concealedBySlot)
        {
            resolvedSlot = concealedBySlot[0];
            return true;
        }

        if (requestedSlot != 0)
        {
            return false;
        }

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
            if (FindConcealedKongSlots(player, slot) is int[] concealedScan)
            {
                resolvedSlot = concealedScan[0];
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
        _verifier.Verify(_state, player, SkillId.SelfDrawnWith13Orphans, card: null, targetCard: null)
        || _verifier.Verify(_state, player, SkillId.SelfDrawnWith7Pairs, card: null, targetCard: null)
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
        return _wins.IsThirteenOrphans(combined, _joker)
            || _wins.IsSevenPairs(combined, _joker)
            || _wins.IsWin(combined, player.Melds, _joker);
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

    private static int BaseScorePer(bool hasJoker, bool sevenPairs, bool thirteenOrphans = false) =>
        (hasJoker ? 2 : 4) * (thirteenOrphans ? 13 : sevenPairs ? 2 : 1);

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

    private static ScoreActionType[] CopyActionTypes(IReadOnlyList<ScoreActionType> source)
    {
        ScoreActionType[] copy = new ScoreActionType[GameState.PlayerCount];
        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            copy[seat] = source[seat];
        }

        return copy;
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
