using Mahjong.Core.Flow;
using Mahjong.Core.Rules;

namespace Mahjong.Session.Sync;

/// <summary>同构决策点种类。</summary>
public enum DecisionKind : byte
{
    /// <summary>己方回合行动（自摸/七对/暗杠/补杠/出牌）。</summary>
    TurnAction = 1,

    /// <summary>他人弃牌后的并发响应窗口（碰/明杠/过）。</summary>
    DiscardResponse = 2,

    /// <summary>他人补杠后的抢杠响应窗口（胡/过）。</summary>
    RobbingKongResponse = 3,

    /// <summary>第 1–7 局结算后的局间确认停顿点（仅允许 <see cref="CommandVerb.Pass"/>）。</summary>
    RoundContinue = 4,
}

/// <summary>
/// 同构决策点上下文：权威端与镜像端同步走到同一 <see cref="DecisionId"/> 后构造并交给每座 <see cref="IPlayerProxy"/>。
/// </summary>
/// <param name="DecisionId">单调递增的决策点编号。</param>
/// <param name="Kind">决策点种类。</param>
/// <param name="StartTick">进入该决策点时的逻辑 tick。</param>
/// <param name="DeadlineTick">超时截止逻辑 tick（仅权威端用于超时裁决，表现层用于倒计时展示）。</param>
/// <param name="TargetTile">目标牌（弃牌响应为目标弃牌，抢杠响应为第 4 张牌，己方回合为 <c>null</c>）。</param>
/// <param name="AllowWinAndKong">己方回合是否允许自摸胡与暗/补杠（碰后直接出牌为 <c>false</c>，其余情形为 <c>true</c>）。</param>
public readonly record struct DecisionContext(
    long DecisionId,
    DecisionKind Kind,
    long StartTick,
    long DeadlineTick,
    Tile? TargetTile,
    bool AllowWinAndKong = true);

/// <summary>
/// 每座独立的玩家代理契约：每个实例绑定单一固定 <see cref="Seat"/>，会话持有长度为 4 的数组、循环内零模式分支。
/// 全部方法非阻塞、零线程同步原语、不读墙钟。
/// </summary>
public interface IPlayerProxy
{
    /// <summary>本代理绑定的唯一固定座位（0–3）。</summary>
    byte Seat { get; }

    /// <summary>通知代理进入新的决策点；代理可按本座局部局面与校验器决定是否弹出 UI 或排程决策。</summary>
    void BeginDecision(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier);

    /// <summary>非阻塞轮询本座对指定决策点的提交命令；尚无提交时返回 <c>false</c>。</summary>
    bool TryPollSubmission(long decisionId, out GameCommand command);

    /// <summary>通知代理该决策点已结束，清理待决提示与未消费提交。</summary>
    void EndDecision(long decisionId);
}
