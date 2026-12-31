using Mahjong.Core.Rules;

namespace Mahjong.Session;

/// <summary>
/// 桌面提示态：与表现回调同点维护、但不经 <see cref="Sync.IPresentationSink"/> 的会话内只读状态，
/// 使静默追帧（断线重连 / 中途观战 / 回放拖动）结束后表现层能直接重建弃牌浮标、摸牌位、补杠待定牌与马牌。
/// 权威与镜像同一份协程同点写入，因此任一镜像追帧后的值与持续在线镜像一致。
/// </summary>
public sealed partial class GameSession
{
    private readonly Tile?[] _drawnTiles = new Tile?[GameState.PlayerCount];
    private readonly List<(byte HorseSeat, Tile Tile)> _roundHorses = [];

    /// <summary>
    /// 本局最近一张仍留在弃牌区的弃牌（出牌座位与牌）；被碰/明杠取走或新局开始时为 null。
    /// </summary>
    public (byte Seat, Tile Tile)? LastDiscard { get; private set; }

    /// <summary>
    /// 已宣告补杠、抢杠窗口尚未结算的（补杠座位, 第 4 张牌）；补杠落地、抢杠胡结算或新局开始时为 null。
    /// </summary>
    public (byte Seat, Tile Tile)? PendingSupplementKong { get; private set; }

    /// <summary>本局已翻出的马牌（归属座位, 牌），按翻出顺序；新局开始时清空。</summary>
    public IReadOnlyList<(byte HorseSeat, Tile Tile)> RoundHorses => _roundHorses;

    /// <summary>
    /// 指定座位本回合摸入且尚未打出/副露的牌；无摸牌时为 null。
    /// 他家在非全景视角下返回 <see cref="Tile.Unknown"/>。
    /// </summary>
    /// <param name="seat">座位 0–3。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public Tile? GetDrawnTile(byte seat)
    {
        RequireSeat(seat);
        return _drawnTiles[seat];
    }

    private void ResetTableCues()
    {
        Array.Clear(_drawnTiles);
        _roundHorses.Clear();
        LastDiscard = null;
        PendingSupplementKong = null;
    }

    private void NoteDrew(byte seat, Tile tile) => _drawnTiles[seat] = tile;

    private void NoteDiscarded(byte seat, Tile tile)
    {
        _drawnTiles[seat] = null;
        LastDiscard = (seat, tile);
    }

    private void NoteSupplementKongDeclared(byte seat, Tile tile)
    {
        _drawnTiles[seat] = null;
        PendingSupplementKong = (seat, tile);
    }

    private void NoteMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
    {
        _drawnTiles[seat] = null;
        if (kind == MeldKind.KongSupplement && PendingSupplementKong is { } pending && pending.Seat == seat)
        {
            PendingSupplementKong = null;
        }

        if (targetSeat != Meld.NoTargetSeat && LastDiscard is { } last)
        {
            for (int index = 0; index < tiles.Count; index++)
            {
                if (tiles[index].Id == last.Tile.Id)
                {
                    LastDiscard = null;
                    break;
                }
            }
        }
    }

    private void NoteHorseRevealed(byte horseSeat, Tile tile) => _roundHorses.Add((horseSeat, tile));

    private void NoteRoundEnded() => PendingSupplementKong = null;
}
