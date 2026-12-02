using Mahjong.Core.Flow;

namespace Mahjong.Session.Sync;

/// <summary>
/// 同构决策点轨迹记录条目（不可变值类型，AOT 兼容）：记录每次决策点完成同步后的关键字段，
/// 用于七端内存对拍逐条比对轨迹一致性。
/// </summary>
/// <param name="DecisionId">同构决策点编号。</param>
/// <param name="Kind">决策点种类。</param>
/// <param name="Verb">权威裁决动词。</param>
/// <param name="Seat">权威裁决座位（无人响应 Pass 为 <c>Meld.NoTargetSeat</c>）。</param>
/// <param name="RoundNo">发生该决策点时的局号（1–8）。</param>
public readonly record struct DecisionTraceEntry(
    long DecisionId,
    DecisionKind Kind,
    CommandVerb Verb,
    byte Seat,
    byte RoundNo);

/// <summary>
/// 可选注入的同构决策轨迹记录器：仅在测试或调试构造时注入，生产默认 <c>null</c> 以保持零堆分配。
/// </summary>
public interface IDecisionTraceRecorder
{
    /// <summary>在决策点消费权威裁决并完成同步后记录一条轨迹。</summary>
    void Record(in DecisionTraceEntry entry);
}
