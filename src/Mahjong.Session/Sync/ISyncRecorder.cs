using Mahjong.Core.Rules;

namespace Mahjong.Session.Sync;

/// <summary>
/// 同构全景同步流录制器契约（D25）：挂接 <see cref="SyncStreamHub"/> 全景流（255），
/// 按权威逻辑 tick 接收连续 <see cref="SyncRecord"/> 并在局边界与终局落盘。
/// 实现必须自行隔离所有 IO 与写入异常，绝不向会话抛出异常或中断对局。
/// </summary>
public interface ISyncRecorder
{
    /// <summary>追加一条来自全景流（255）的同步记录（跳过 <see cref="SeatControlKind.UiAttachMode"/>）。</summary>
    /// <param name="authorityTick">产生该记录时的权威逻辑 tick。</param>
    /// <param name="record">全景流同步记录（携带 1..N 连续 <see cref="SyncRecord.Seq"/>）。</param>
    void Write(long authorityTick, in SyncRecord record);

    /// <summary>通知一局开始，用于自采样 Index 的局首帧偏移与起始帧号。</summary>
    /// <param name="roundNo">局号 1–8。</param>
    /// <param name="authorityTick">开局时的权威逻辑 tick。</param>
    void OnRoundStarted(byte roundNo, long authorityTick);

    /// <summary>通知一局结算结束，用于回填 Index 赢家与四座净变化并切分本局末帧。</summary>
    /// <param name="result">单局结算快照。</param>
    void OnRoundEnded(RoundResult result);

    /// <summary>把已写入的字节刷到存储；不改变批边界。</summary>
    void Flush();

    /// <summary>正常收尾：写 Index 与 Trailer 并关闭文件。</summary>
    /// <param name="finalPublicStateHash">
    /// 全景终态哈希，即 <c>StateHash.ComputePublicView(session.State, 255)</c>（64 位小写十六进制）。
    /// </param>
    void Complete(string finalPublicStateHash);

    /// <summary>失败收尾：置 Trailer flags 为 0 并关闭文件；重复调用无副作用。</summary>
    /// <param name="reason">可读的失败原因。</param>
    void Fail(string reason);
}
