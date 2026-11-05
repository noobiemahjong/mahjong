namespace Mahjong.Session.Stream;

/// <summary>流帧：序号、产出 tick、种类与已按流可见性编码的 payload。</summary>
/// <param name="Seq">全局事件序号，从 1 起按产出顺序单调递增；同一会话的六条流对同一事件取同一值。</param>
/// <param name="Tick">产出该事件的逻辑 tick。</param>
/// <param name="Kind">事件种类；不取 <see cref="StreamEventKind.Batch"/>。</param>
/// <param name="Payload">按流可见性编码的 payload；只读内存，由流缓存持有，调用方不得写入。</param>
public readonly record struct StreamFrame(long Seq, long Tick, StreamEventKind Kind, ReadOnlyMemory<byte> Payload);
