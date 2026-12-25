using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Client.Network;

/// <summary>
/// 局域网本座真人玩家代理（M2.6 T-6）：绑定本座（0–3），在 <see cref="BeginDecision"/> 中复核本座局部合法动作；
/// 并发响应窗口（<see cref="DecisionKind.DiscardResponse"/> / <see cref="DecisionKind.RobbingKongResponse"/>）
/// 无合法动作时不弹 UI、也不上发 <see cref="CommandVerb.Pass"/>（与服务端隐式自动 Pass 配合）。
/// 玩家点击操作先过本地 <see cref="ICardAndSkillVerifier"/> 预校验，通过后上发 <c>Command(decisionId, ...)</c>
/// 并锁定该 <c>decisionId</c> 直到对应 <c>ActionAnswer</c> 消费结束，不预测、不提前扣牌、不回滚。
/// </summary>
public sealed class LanUiPlayerProxy : IPlayerProxy
{
    private readonly LocalUiPlayerProxy _local;
    private readonly Action<long, CommandVerb, ushort, ushort> _sendCommand;
    private long _lockedDecisionId;

    /// <summary>构造局域网本座真人代理（支持翻鬼每局动态读取鬼牌）。</summary>
    public LanUiPlayerProxy(
        byte seat,
        IWinChecker wins,
        Func<TileType> jokerProvider,
        Action<long, CommandVerb, ushort, ushort> sendCommand)
    {
        ArgumentNullException.ThrowIfNull(wins);
        ArgumentNullException.ThrowIfNull(jokerProvider);
        ArgumentNullException.ThrowIfNull(sendCommand);

        _local = new LocalUiPlayerProxy(seat, LocalUiPlayerProxy.CreateRobbingKongPredicate(wins, jokerProvider));
        _sendCommand = sendCommand;
    }

    /// <summary>构造局域网本座真人代理。</summary>
    /// <param name="seat">本座座位号 0–3。</param>
    /// <param name="wins">只读胡牌判定器（与服务端同口径判定抢杠胡）。</param>
    /// <param name="joker">当前规则鬼牌类型。</param>
    /// <param name="sendCommand">上行回调：<c>(decisionId, verb, slot, cardId)</c>。</param>
    public LanUiPlayerProxy(
        byte seat,
        IWinChecker wins,
        TileType joker,
        Action<long, CommandVerb, ushort, ushort> sendCommand)
        : this(seat, wins, () => joker, sendCommand)
    {
    }

    /// <inheritdoc />
    public byte Seat => _local.Seat;

    /// <summary>当前是否处于可操作提示状态（已锁定待服务器裁决的决策不再视为可点击）。</summary>
    public bool IsPromptOpen => _local.IsPromptOpen && !IsLocked;

    /// <summary>当前活跃的决策点上下文（含已发送待裁决的决策点，供倒计时展示）。</summary>
    public DecisionContext? ActiveDecision => _local.ActiveDecision;

    /// <summary>当前开放提示的本地合法动词位集；已锁定或无提示时返回 <see cref="AllowedVerbs.None"/>。</summary>
    public AllowedVerbs AvailableVerbs => IsPromptOpen ? _local.AvailableVerbs : AllowedVerbs.None;

    /// <summary>当前决策点是否已上发命令并处于防连点锁定态。</summary>
    public bool IsLocked =>
        _local.ActiveDecision is DecisionContext active && _lockedDecisionId == active.DecisionId;

    /// <inheritdoc />
    public void BeginDecision(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier)
    {
        _local.BeginDecision(in context, localState, verifier);
        if (_lockedDecisionId != 0 && (_local.ActiveDecision is not DecisionContext active || active.DecisionId != _lockedDecisionId))
        {
            _lockedDecisionId = 0;
        }
    }

    /// <summary>
    /// 镜像模式下永不在本地裁决决策点；所有裁决唯一等待服务端 <see cref="SyncKind.ActionAnswer"/> 到达。
    /// </summary>
    public bool TryPollSubmission(long decisionId, out GameCommand command)
    {
        command = default;
        return false;
    }

    /// <inheritdoc />
    public void EndDecision(long decisionId)
    {
        _local.EndDecision(decisionId);
        if (_lockedDecisionId == decisionId)
        {
            _lockedDecisionId = 0;
        }
    }

    /// <summary>
    /// 玩家点击牌或动作按钮时的唯一上行入口：先过本地 <see cref="ICardAndSkillVerifier"/> 预校验，
    /// 通过后锁定 <c>decisionId</c> 并上发命令；绝不修改本地手牌或预测结果。
    /// </summary>
    /// <param name="localState">镜像会话当前状态。</param>
    /// <param name="verifier">本地动作校验器。</param>
    /// <param name="verb">动作动词。</param>
    /// <param name="slot">手牌槽位（出牌时必填；其余动作为 0）。</param>
    /// <param name="cardId">物理牌 id（出牌时必填；其余动作为 0）。</param>
    /// <returns>通过预校验并已发出上行命令返回 <c>true</c>。</returns>
    public bool TrySubmitAction(
        GameState localState,
        ICardAndSkillVerifier verifier,
        CommandVerb verb,
        ushort slot = 0,
        ushort cardId = 0)
    {
        ArgumentNullException.ThrowIfNull(localState);
        ArgumentNullException.ThrowIfNull(verifier);

        if (!IsPromptOpen || _local.ActiveDecision is not DecisionContext active)
        {
            return false;
        }

        if (!IsVerbAllowed(_local.AvailableVerbs, verb))
        {
            return false;
        }

        if (!PreValidate(in active, localState, verifier, verb, slot, cardId))
        {
            return false;
        }

        _lockedDecisionId = active.DecisionId;
        _sendCommand(active.DecisionId, verb, slot, cardId);
        return true;
    }

    private bool PreValidate(
        in DecisionContext active,
        GameState localState,
        ICardAndSkillVerifier verifier,
        CommandVerb verb,
        ushort slot,
        ushort cardId)
    {
        PlayerState player = localState.Players[Seat];
        return verb switch
        {
            CommandVerb.Discard => PreValidateDiscard(localState, player, verifier, slot, cardId),
            CommandVerb.Pong => active.Kind == DecisionKind.DiscardResponse
                && active.TargetTile is Tile pongTarget
                && verifier.Verify(localState, player, SkillId.Pong, null, pongTarget),
            CommandVerb.Kong => active.Kind switch
            {
                DecisionKind.TurnAction => active.AllowWinAndKong && verifier.Verify(localState, player, SkillId.Kong, null, null),
                DecisionKind.DiscardResponse => active.TargetTile is Tile kongTarget
                    && verifier.Verify(localState, player, SkillId.Kong, null, kongTarget),
                _ => false,
            },
            CommandVerb.Win => active.Kind switch
            {
                DecisionKind.TurnAction => active.AllowWinAndKong
                    && (verifier.Verify(localState, player, SkillId.SelfDrawnWith13Orphans, null, null)
                        || verifier.Verify(localState, player, SkillId.SelfDrawnWith7Pairs, null, null)
                        || verifier.Verify(localState, player, SkillId.SelfDrawn, null, null)),
                DecisionKind.RobbingKongResponse => (_local.AvailableVerbs & AllowedVerbs.Win) != 0,
                _ => false,
            },
            CommandVerb.Pass => (_local.AvailableVerbs & AllowedVerbs.Pass) != 0,
            _ => false,
        };
    }

    private static bool PreValidateDiscard(
        GameState localState,
        PlayerState player,
        ICardAndSkillVerifier verifier,
        ushort slot,
        ushort cardId)
    {
        if (slot >= player.Hand.Count)
        {
            return false;
        }

        Tile tile = player.Hand[slot];
        if (tile.IsUnknown || tile.Id != cardId)
        {
            return false;
        }

        return verifier.Verify(localState, player, null, tile, null);
    }

    private static bool IsVerbAllowed(AllowedVerbs allowed, CommandVerb verb) => verb switch
    {
        CommandVerb.Discard => (allowed & AllowedVerbs.Discard) != 0,
        CommandVerb.Pong => (allowed & AllowedVerbs.Pong) != 0,
        CommandVerb.Kong => (allowed & AllowedVerbs.Kong) != 0,
        CommandVerb.Win => (allowed & AllowedVerbs.Win) != 0,
        CommandVerb.Pass => (allowed & AllowedVerbs.Pass) != 0,
        _ => false,
    };
}
