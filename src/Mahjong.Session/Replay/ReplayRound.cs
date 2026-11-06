namespace Mahjong.Session.Replay;

/// <summary>回放 Index 的一局：局号、局首帧序号、赢家座位与四座净变化。</summary>
/// <param name="RoundNo">局号 1–8。</param>
/// <param name="StartTick">局首帧序号（0 基），即该局 RoundStarted 所在的顶层帧序号。</param>
/// <param name="WinnerSeat">赢家座位 0–3；-1 表示流局。</param>
/// <param name="ScoreDelta">四座净变化，长度必须为 4，四值之和为 0。</param>
public readonly record struct ReplayRound(byte RoundNo, long StartTick, sbyte WinnerSeat, int[] ScoreDelta);
