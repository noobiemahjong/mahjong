namespace Mahjong.Session.Replay;

/// <summary>
/// 回放结构校验的失败分类；一项对应 T-2 §5 校验表的一类，数值只在进程内使用、不落盘。
/// </summary>
public enum ReplayErrorKind
{
    /// <summary>文件过短，Header、Index 或帧读取越过可用字节。</summary>
    Truncated,

    /// <summary>前四字节不是 MJR1。</summary>
    Magic,

    /// <summary>formatVersion 不等于 <see cref="ReplayFormat.Version"/>（含旧事件流 v1 文件，不做迁移）。</summary>
    UnsupportedVersion,

    /// <summary>protocolVersion 不等于当前协议版本。</summary>
    ProtocolVersion,

    /// <summary>rulesVersion 不等于当前规则版本。</summary>
    RulesVersion,

    /// <summary>Trailer 反读等式不成立，或 Index 起点落在 Header 之前。</summary>
    TrailerBounds,

    /// <summary>Body 段 SHA-256 与 Trailer 记录不一致。</summary>
    BodyHash,

    /// <summary>Trailer 记录的顶层帧数与 Body 实际顶层帧数不等。</summary>
    FrameCount,

    /// <summary>帧长不在 [2, 65535]，或帧越过 Index 起点。</summary>
    FrameLength,

    /// <summary>顶层帧类型不是 Batch 或 0x10–0x1A，或 Batch 子帧类型非法。</summary>
    FrameType,

    /// <summary>Batch 子帧数与封包内 frameCount 字段不等。</summary>
    BatchMismatch,

    /// <summary>Index 的局数、checkpoints 计数、长度或 firstFrameOffset 越界。</summary>
    IndexBounds,
}
