namespace Mahjong.Session.Stream;

/// <summary>
/// 录制器：接收全景流的新帧并写出录制文件。实现归回放文件任务，本接口只固定会话的调用面。
/// 会话在每次产生新帧的 <c>Step</c> 末按顺序调 <see cref="Write"/> 与其后的 <see cref="Flush"/>，
/// 收尾时调 <see cref="Complete"/>；任一调用抛异常由会话捕获并转为一次 <see cref="Fail"/>。
/// </summary>
public interface ISessionRecorder
{
    /// <summary>追加一帧。</summary>
    /// <param name="frame">全景流的新帧；种类不取 <see cref="StreamEventKind.Batch"/>。</param>
    void Write(StreamFrame frame);

    /// <summary>把已追加的帧写出到存储；没有新帧时也应可调用。</summary>
    void Flush();

    /// <summary>正常收尾：记录终态哈希并关闭录制。</summary>
    /// <param name="finalStateHash">整场终态哈希，64 个小写十六进制字符。</param>
    void Complete(string finalStateHash);

    /// <summary>失败收尾：保留已写帧与装配的回放 id，标记录制不完整并关闭。</summary>
    /// <param name="reason">可读的失败原因。</param>
    void Fail(string reason);
}
