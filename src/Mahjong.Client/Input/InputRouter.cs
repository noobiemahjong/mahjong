using Godot;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Client.Input;

/// <summary>
/// 人类命令的唯一出口（D25）：绑定本座 <see cref="LocalUiPlayerProxy"/> 与局面 <see cref="GameState"/>，
/// 从当前活跃决策点取 <see cref="DecisionContext.DecisionId"/>，经代理提交本座指令。
/// 提交被拒时打印原因、保持局面、不重试。
/// </summary>
public sealed class InputRouter
{
    private readonly LocalUiPlayerProxy _proxy;
    private readonly GameState _state;

    /// <summary>绑定本端真人代理与局面状态；不读局面、不提交。</summary>
    /// <param name="proxy">本座真人代理。</param>
    /// <param name="state">当前会话局面状态（用于读取出牌槽位的物理牌 id）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="proxy"/> 或 <paramref name="state"/> 为 null。</exception>
    public InputRouter(LocalUiPlayerProxy proxy, GameState state)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        ArgumentNullException.ThrowIfNull(state);
        _proxy = proxy;
        _state = state;
    }

    /// <summary>
    /// 提交一个动词：当前无活跃决策提示、动词不在本地合法集或出牌槽位越界时返回 false。
    /// </summary>
    /// <param name="verb">要提交的动词。</param>
    /// <param name="handSlot">出牌用的手牌域槽位；非出牌动词忽略。</param>
    /// <returns>代理接受返回 true；被拒或无活跃决策返回 false。</returns>
    public bool SubmitVerb(CommandVerb verb, int handSlot)
    {
        if (!_proxy.IsPromptOpen || _proxy.ActiveDecision is not DecisionContext decision)
        {
            return false;
        }

        ushort cardId = 0;
        int slot = 0;
        if (verb == CommandVerb.Discard)
        {
            TileZone hand = _state.Players[_proxy.Seat].Hand;
            if (handSlot < 0 || handSlot >= hand.Count)
            {
                return false;
            }

            Tile tile = hand[handSlot];
            if (tile.IsUnknown)
            {
                return false;
            }

            cardId = tile.Id;
            slot = handSlot;
        }

        if (!_proxy.SubmitFromUi(decision.DecisionId, verb, slot, cardId))
        {
            GD.PrintErr($"command rejected: decision={decision.DecisionId} verb={verb} slot={slot}");
            return false;
        }

        return true;
    }

    /// <summary>出牌：等价于 <see cref="SubmitVerb"/> 传 <see cref="CommandVerb.Discard"/>。</summary>
    /// <param name="handSlot">手牌域槽位。</param>
    /// <returns>接受返回 true。</returns>
    public bool SubmitDiscard(int handSlot) => SubmitVerb(CommandVerb.Discard, handSlot);
}
