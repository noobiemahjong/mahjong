using Mahjong.Session.Stream;

namespace Mahjong.Session.Replay;

/// <summary>回放 Body 展开后的一帧：顶层帧序号、事件种类与原始 payload。</summary>
/// <param name="FrameIndex">所属顶层帧的序号（0 基）；同一 Batch 的子帧共享该值。</param>
/// <param name="Kind">事件种类；Batch 已展开，不会出现 <see cref="StreamEventKind.Batch"/> 或 <see cref="StreamEventKind.HandSync"/>。</param>
/// <param name="Payload">已解码的事件 payload，不含长度与类型前缀。</param>
public readonly record struct ReplayFrame(int FrameIndex, StreamEventKind Kind, ReadOnlyMemory<byte> Payload);
