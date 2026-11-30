using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Session;
using Mahjong.Session.Replay;

namespace Mahjong.Client.View;

/// <summary>
/// 回放视图：按回放帧中的会话事件累积显示状态，再投影成 <see cref="TableViewState"/>。
/// 逐事件应用与累积状态在 <see cref="EventViewCore"/> 内，本类只负责回放侧的投影口径：
/// 观察者固定座位 0、四家都给真手牌、手牌张数取累积牌面（<see cref="EventViewCore.HandOf"/>）、
/// <see cref="PlayerView.RevealedTiles"/> 恒空。重置后重放同一段帧序列得到同一快照。
/// 同一段帧序列重置后重放两次得到同一快照；座位 0 之外只经 <see cref="PlayerView.HandTiles"/> 暴露。
/// 马牌表只累积、不参与渲染，快照不暴露；座位状态表经 <see cref="PlayerView.SeatState"/> 暴露。
/// </summary>
public sealed class ReplayView
{
    /// <summary>固定四座。</summary>
    private const int SeatCount = 4;

    private readonly EventViewCore _core;

    /// <summary>创建回放视图。</summary>
    /// <param name="content">内容目录：牌面标签、鬼牌判定与手牌展示序都取它。</param>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> 为 null。</exception>
    public ReplayView(ContentCatalog content)
    {
        _core = new EventViewCore(content);
    }

    /// <summary>打开/重放期间被按损坏跳过的事件数；宿主可据此提示数据异常。</summary>
    public int SkippedFrameCount => _core.SkippedFrameCount;

    /// <summary>清空全部累积状态；静默重放从文件头开始前调用。</summary>
    public void Reset() => _core.Reset();

    /// <summary>按文件顺序逐帧累积；已累积的帧不会被回退，回退由调用方 <see cref="Reset"/> 后重新喂入实现。</summary>
    /// <param name="frames">从文件头到目标帧的帧序列，顺序同回放 Body。</param>
    /// <remarks>
    /// 结构合法但语义非法的帧不抛异常，只跳过：座号不在 0–3 的事件整条跳过；
    /// <c>Deal</c> / <c>HandSync</c> 逐项丢弃牌 id 不在 1–136 的牌，余项仍替换手牌；
    /// <c>Drew</c> 的牌 id 非法时不加牌，但仍更新余牌与状态行（与 <c>TileId = -1</c> 的既有降级一致）；
    /// <c>Discarded</c> 的牌 id 非法时整条跳过（不撤手牌、不落位、不改状态行，状态行需要合法牌面标签）；
    /// <c>Meld</c> 的座号或目标座越界、牌 id 含非法项或牌 id 为空时整条跳过，不做部分应用。
    /// 载荷非法按损坏处理：只跳过该事件、不抛给宿主；逐事件规则见 <see cref="EventViewCore.Apply"/>。
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="frames"/> 为 null。</exception>
    public void ApplyRange(IReadOnlyList<ReplayFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);

        for (int index = 0; index < frames.Count; index++)
        {
            _core.Apply(frames[index].Kind, frames[index].Payload);
        }
    }

    /// <summary>
    /// 只改状态行文案，供宿主写拖动预览（<c>跳至第 {t} 帧</c>）；不动累积状态。
    /// 下一次 <see cref="Reset"/> 或事件转移会覆盖它，状态行因此只有本类一个来源。
    /// </summary>
    /// <param name="statusLine">预览文案。</param>
    /// <exception cref="ArgumentNullException"><paramref name="statusLine"/> 为 null。</exception>
    public void SetStatusLine(string statusLine) => _core.SetStatusLine(statusLine);

    /// <summary>
    /// 投影当前累积为牌桌快照：观察者固定座位 0，四家都给真手牌，无选中、无可用动作。
    /// </summary>
    /// <returns>本帧的只读牌桌快照。</returns>
    public TableViewState Build()
    {
        var players = new PlayerView[SeatCount];
        for (byte seat = 0; seat < SeatCount; seat++)
        {
            // 观察者固定座位 0，相对座位与座位号同值。
            byte seatState = _core.SeatStateOf(seat);
            players[seat] = new PlayerView(
                seat,
                seat,
                PlayerName(seat),
                (short)_core.ScoreOf(seat),
                _core.BankerSeat == seat,
                _core.CurrentSeat == seat,
                _core.HandOf(seat).Count,
                _core.MeldsOf(seat),
                _core.DiscardsOf(seat),
                _core.HandTilesOf(seat),
                _core.RevealedTilesOf(seat),
                (SeatState)seatState,
                seatState == (byte)SeatState.Online,
                (ushort)(seat + 1),
                _core.MeldGroupsOf(seat),
                _core.LastDrawnTileIdOf(seat),
                _core.HasDrawnTileOf(seat));
        }

        return new TableViewState(
            _core.RoundNo,
            0,
            _core.WallCount,
            players,
            _core.SelfHandOf(0),
            null,
            Array.Empty<CommandVerb>(),
            _core.StatusLine,
            _core.HorseTiles(),
            _core.LastDiscardTileId,
            -1,
            "全景回放");
    }

    /// <summary>显示名按 D-M1-12：座位 s 的玩家名是 <c>玩家{s+1}</c>。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>玩家名。</returns>
    private static string PlayerName(byte seat) => "玩家" + (seat + 1);
}
