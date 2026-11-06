namespace Mahjong.Session.Replay;

/// <summary>
/// 回放结构校验失败：携带失败分类与可读消息；消息统一含 offset、expected、actual 三个定位项。
/// 由读取路径抛出，调用方按 <see cref="Kind"/> 分类，不据此改写文件。
/// </summary>
/// <remarks>
/// 回放结构失败的统一捕获点。框架自带的 <c>InvalidDataException</c> 是密封类、不能作基类，
/// 因此本类型直接继承 <see cref="Exception"/>，与仓内其他自定义异常一致。
/// </remarks>
public sealed class ReplayFormatException : Exception
{
    /// <summary>创建异常。</summary>
    /// <param name="kind">失败分类。</param>
    /// <param name="message">可读消息。</param>
    public ReplayFormatException(ReplayErrorKind kind, string message)
        : base(message)
    {
        Kind = kind;
    }

    /// <summary>创建异常并保留内部异常。</summary>
    /// <param name="kind">失败分类。</param>
    /// <param name="message">可读消息。</param>
    /// <param name="innerException">触发本次失败的内部异常。</param>
    public ReplayFormatException(ReplayErrorKind kind, string message, Exception? innerException)
        : base(message, innerException)
    {
        Kind = kind;
    }

    /// <summary>失败分类。</summary>
    public ReplayErrorKind Kind { get; }

    /// <summary>按定位项构造异常：消息含 offset=、expected、actual。</summary>
    /// <param name="kind">失败分类。</param>
    /// <param name="offset">失败位置，距所在段起点 0 基。</param>
    /// <param name="expected">期望值或期望长度。</param>
    /// <param name="actual">实际值或实际长度。</param>
    /// <param name="detail">可选的补充说明。</param>
    /// <returns>带定位消息的异常实例。</returns>
    public static ReplayFormatException At(
        ReplayErrorKind kind,
        long offset,
        string expected,
        string actual,
        string? detail = null)
    {
        string message = detail is null
            ? "回放格式校验失败（" + kind + "）：offset=" + offset + "，expected=" + expected + "，actual=" + actual + "。"
            : "回放格式校验失败（" + kind + "）：offset=" + offset + "，expected=" + expected + "，actual=" + actual + "；" + detail + "。";
        return new ReplayFormatException(kind, message);
    }
}
