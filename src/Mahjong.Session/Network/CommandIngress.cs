using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Network;

/// <summary>
/// 大厅命令消费委托：与 <see cref="TcpSessionHost.TryHandleLobbyCommand"/> 同构。
/// 返回 true 表示 verb 6/7 已被大厅消费，命令入站不再组 <c>GameCommand</c>/提交（C6）。
/// </summary>
/// <param name="verb">命令动词。</param>
/// <param name="seat">连接绑定的座位；观战/未加入为 255。</param>
internal delegate bool LobbyCommandFilter(byte verb, byte seat);

/// <summary>
/// 带 slot 参数的大厅命令消费委托：与 <see cref="TcpSessionHost.TryHandleLobbyCommand"/> 同构。
/// </summary>
/// <param name="verb">命令动词。</param>
/// <param name="seat">连接绑定的座位；观战/未加入为 255。</param>
/// <param name="slot">命令 slot 字段（用于区分准备与取消准备）。</param>
internal delegate bool LobbyCommandWithSlotFilter(byte verb, byte seat, ushort slot);

/// <summary>
/// 命令提交委托：与 <see cref="NetworkSessionAdapter.Submit(in GameCommand)"/> 同构。
/// 宿主注入适配器，测试用替身统计提交次数。
/// </summary>
/// <param name="command">已通过座位与符号复核的命令。</param>
/// <returns>会话提交结果。</returns>
internal delegate SubmitResult CommandSubmitter(in GameCommand command);

/// <summary>Ack 判定结果：忽略旧值、更新游标或断开连接。</summary>
internal enum AckDecision : byte
{
    /// <summary>旧值或等值 ack：不改 <c>lastAckSeq</c>。</summary>
    Ignore = 0,

    /// <summary>范围内的新值：<c>lastAckSeq</c> 前进。</summary>
    Update = 1,

    /// <summary>越界或负值：断开，不夹取。</summary>
    Close = 2,
}

/// <summary>
/// Ack 规则（T-2 §6、D-M2-35）：<c>ack &lt; 0</c> 或 <c>ack &gt; stream.LastSeq</c> 断开且不夹取；
/// 范围内 <c>lastAckSeq</c> 单调不减，旧值（含相等）忽略。纯判定，不读写连接状态。
/// </summary>
internal static class AckRules
{
    /// <summary>
    /// 判定一条 ack。<paramref name="lastAckSeq"/> 只在返回 <see cref="AckDecision.Update"/> 时前进，
    /// 其余分支原样回带 <paramref name="previousLastAck"/>，调用方据此拒绝回退与夹取。
    /// </summary>
    /// <param name="ack">客户端 <c>lastAppliedSeq</c>。</param>
    /// <param name="lastSeq">该连接所选流的 <c>LastSeq</c>。</param>
    /// <param name="previousLastAck">该连接当前 <c>lastAckSeq</c>。</param>
    /// <param name="lastAckSeq">判定后的 <c>lastAckSeq</c>。</param>
    /// <returns>忽略、更新或断开。</returns>
    internal static AckDecision Evaluate(long ack, long lastSeq, long previousLastAck, out long lastAckSeq)
    {
        lastAckSeq = previousLastAck;
        if (ack < 0 || ack > lastSeq)
        {
            return AckDecision.Close;
        }

        if (ack <= previousLastAck)
        {
            return AckDecision.Ignore;
        }

        lastAckSeq = ack;
        return AckDecision.Update;
    }
}

/// <summary>
/// 命令入站（A3/A9/C3/C10）：解析 Command、校验 <c>requestId</c>/<c>clientSeq</c> 符号与 verb 范围、让大厅消费 verb 6/7、
/// 复核连接座位、按 <c>(seat, requestId&gt;0)</c> 去重后提交会话。解析失败、符号为负、verb 越界、座位未绑定返回 false
/// 并把断开交给宿主（唯一关闭归口，D-M2-36）；会话的业务拒绝只回带结果、不断开。本类不碰连接与时钟。
/// 幂等表只在宿主 Pump 线程读写，进程内有效、无持久化；<c>GameSession</c> 本身不缓存命令。
/// </summary>
internal sealed class CommandIngress
{
    private readonly Dictionary<(byte Seat, long RequestId), SubmitResult> _applied = [];

    /// <summary>幂等表条目数；只用于结构断言与诊断，不是协议面。</summary>
    internal int AppliedCount => _applied.Count;

    /// <summary>
    /// 处理一帧 Command。
    /// </summary>
    /// <param name="seat">连接绑定座位；观战/未加入为 255。</param>
    /// <param name="payload">Command 帧 payload（帧壳已由读任务剥掉）。</param>
    /// <param name="receivedTick">提交时取的会话 tick，写入 <c>GameCommand.ReceivedTick</c>。</param>
    /// <param name="tryLobbyCommand">大厅消费委托；null 表示宿主没有大厅（仅测试）。</param>
    /// <param name="submit">会话提交委托；null 表示会话尚未开局。</param>
    /// <param name="closeReason">需要断开时的原因串；正常处理为 null。</param>
    /// <param name="result">提交结果；大厅命令被消费时为 <c>Accepted=true</c> 的占位结果。</param>
    /// <returns>连接可继续返回 true；必须断开返回 false。</returns>
    internal bool Handle(
        byte seat,
        ReadOnlySpan<byte> payload,
        long receivedTick,
        LobbyCommandFilter? tryLobbyCommand,
        CommandSubmitter? submit,
        out string? closeReason,
        out SubmitResult result,
        bool deduplicate = true) =>
        HandleWithSlot(
            seat,
            payload,
            receivedTick,
            tryLobbyCommand is null ? null : (verb, targetSeat, _) => tryLobbyCommand(verb, targetSeat),
            submit,
            out closeReason,
            out result,
            deduplicate);

    /// <summary>
    /// 处理一帧 Command，并将 <c>slot</c> 透传给大厅命令消费委托。
    /// </summary>
    internal bool HandleWithSlot(
        byte seat,
        ReadOnlySpan<byte> payload,
        long receivedTick,
        LobbyCommandWithSlotFilter? tryLobbyCommand,
        CommandSubmitter? submit,
        out string? closeReason,
        out SubmitResult result,
        bool deduplicate = true,
        bool ignoreLateGameCommandWhenNotStarted = false)
    {
        closeReason = null;
        result = default;

        if (!FrameCodec.TryParseCommand(payload, out CommandMessage message))
        {
            closeReason = "malformed-command";
            return false;
        }

        // 符号校验先于大厅分派：verb 6/7 同样是 Command 帧，同样受负值断开约束。
        if (message.DecisionId < 0)
        {
            closeReason = "decision-id-negative";
            return false;
        }

        if (message.ClientSeq < 0)
        {
            closeReason = "client-seq-negative";
            return false;
        }

        // verb 范围：CommandVerb 只有 1–5，6/7 只走大厅；其余是坏帧级违规，在分流前断开且不提交。
        if (message.Verb is < (byte)CommandVerb.Discard or > LobbyVerbs.Ready)
        {
            closeReason = "unknown-verb";
            return false;
        }

        // 大厅命令先消费：verb 6/7 由 LobbyState 处理、不进 Submit。
        if (tryLobbyCommand is not null && tryLobbyCommand(message.Verb, seat, message.Slot))
        {
            // 观战或未加入座位发 Command 一律断开：大厅命令也不例外。
            if (seat == TcpSessionHost.UnboundSeat)
            {
                closeReason = "seat-not-bound";
                return false;
            }

            result = new SubmitResult(true, null, message.DecisionId);
            return true;
        }

        if (seat == TcpSessionHost.UnboundSeat)
        {
            closeReason = "seat-not-bound";
            return false;
        }

        if (submit is null)
        {
            if (ignoreLateGameCommandWhenNotStarted)
            {
                result = new SubmitResult(false, "session-ended", message.DecisionId);
                return true;
            }

            closeReason = "session-not-started";
            return false;
        }

        // decisionId > 0 才查表；命中只回上次结果、不再 Submit。
        // 宿主已装配 NetworkSessionAdapter 时由适配器统一持桶与清桶（deduplicate=false），避免两套表不同步。
        if (deduplicate && message.DecisionId > 0 && _applied.TryGetValue((seat, message.DecisionId), out SubmitResult prior))
        {
            result = prior;
            return true;
        }

        GameCommand command = new(
            message.ClientSeq,
            receivedTick,
            seat,
            (CommandVerb)message.Verb,
            message.Slot,
            message.CardId,
            message.DecisionId);
        SubmitResult submitted = submit(in command);
        result = submitted;
        if (!submitted.Accepted)
        {
            // 业务拒绝（无活跃决策/已被隐式自动 Pass 结案的迟到包/已应答）不是协议违规：不断开、不入表。
            return true;
        }

        if (deduplicate && message.DecisionId > 0)
        {
            _applied[(seat, message.DecisionId)] = submitted;
        }

        return true;
    }
}
