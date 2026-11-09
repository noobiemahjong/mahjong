namespace Mahjong.Session.Replay;

/// <summary>
/// 回放拒播的五类原因；一项对应打开期校验顺序的一步，数值只在进程内使用、不落盘。
/// </summary>
public enum ReplayRejectionKind
{
    /// <summary>文件读取失败：IO、权限或文件不存在。</summary>
    Unreadable,

    /// <summary>结构校验失败：除协议/规则版本外的全部格式错误，含 formatVersion。</summary>
    Format,

    /// <summary>Header 的 protocolVersion 与当前协议版本不等。</summary>
    ProtocolVersion,

    /// <summary>Header 的 rulesVersion 与当前规则版本不等。</summary>
    RulesVersion,

    /// <summary>Header 的 contentHash 与内容目录的 contentHash 逐字节不等。</summary>
    ContentHash,
}

/// <summary>
/// 回放拒播：携带失败分类与可读明细；<see cref="Exception.Message"/> 含 <see cref="Detail"/>，供日志与文案共用。
/// 由 <see cref="ReplaySource.Open"/> 抛出，调用方按 <see cref="Kind"/> 分类，不据此改写文件。
/// </summary>
public sealed class ReplayRejectedException : Exception
{
    /// <summary>创建拒播异常。</summary>
    /// <param name="kind">失败分类。</param>
    /// <param name="detail">可读明细，不能为 null。</param>
    /// <exception cref="ArgumentNullException"><paramref name="detail"/> 为 null。</exception>
    public ReplayRejectedException(ReplayRejectionKind kind, string detail)
        : base(FormatMessage(kind, detail))
    {
        ArgumentNullException.ThrowIfNull(detail);
        Kind = kind;
        Detail = detail;
    }

    /// <summary>创建拒播异常并保留内部异常。</summary>
    /// <param name="kind">失败分类。</param>
    /// <param name="detail">可读明细，不能为 null。</param>
    /// <param name="innerException">触发本次失败的内部异常。</param>
    /// <exception cref="ArgumentNullException"><paramref name="detail"/> 为 null。</exception>
    public ReplayRejectedException(ReplayRejectionKind kind, string detail, Exception? innerException)
        : base(FormatMessage(kind, detail), innerException)
    {
        ArgumentNullException.ThrowIfNull(detail);
        Kind = kind;
        Detail = detail;
    }

    /// <summary>失败分类。</summary>
    public ReplayRejectionKind Kind { get; }

    /// <summary>可读明细；文案与日志只读该值，不解析 <see cref="Exception.Message"/>。</summary>
    public string Detail { get; }

    /// <summary>把分类与明细拼成异常消息，保证消息包含明细。</summary>
    /// <param name="kind">失败分类。</param>
    /// <param name="detail">可读明细。</param>
    /// <returns>异常消息。</returns>
    private static string FormatMessage(ReplayRejectionKind kind, string detail) =>
        "回放被拒播（" + kind + "）：" + detail;
}
