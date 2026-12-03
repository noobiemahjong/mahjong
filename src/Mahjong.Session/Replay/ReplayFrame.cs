using Mahjong.Session.Sync;

namespace Mahjong.Session.Replay;

/// <summary>回放 v2 Body 展开后的一条全景同步记录：所属顶层批帧序号、权威逻辑 tick 与同步原语记录。</summary>
/// <param name="FrameIndex">所属顶层批帧的序号（0 基）；同一 tick 批内的记录共享该值。</param>
/// <param name="AuthorityTick">产生该批记录时的权威逻辑 tick。</param>
/// <param name="Record">全景流（255）中的同步记录，携带从 1 开始严格连续的 <see cref="SyncRecord.Seq"/>。</param>
public readonly record struct ReplayFrame(int FrameIndex, long AuthorityTick, SyncRecord Record);
