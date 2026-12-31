using Mahjong.Core.Rules;

namespace Mahjong.Session.Sync;

/// <summary>
/// 纯表现输出接缝：流程层通过本接口发出表现意图，表现层实现动画/音效/UI 更新且永不阻塞逻辑 tick。
/// </summary>
public interface IPresentationSink
{
    /// <summary>一局开始。</summary>
    void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak);

    /// <summary>某座发牌完成。</summary>
    void OnDealt(byte seat, IReadOnlyList<Tile> tiles);

    /// <summary>某座回合开始。</summary>
    void OnTurnStarted(byte seat, long deadlineTick);

    /// <summary>某座摸牌（正常或杠补）。</summary>
    void OnDrew(byte seat, Tile tile, ushort wallCount);

    /// <summary>某座出牌。</summary>
    void OnDiscarded(byte seat, int slot, Tile tile);

    /// <summary>某座声明副露（碰/明杠/暗杠/补杠）。</summary>
    void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat);

    /// <summary>翻出马牌。</summary>
    void OnHorseRevealed(byte horseSeat, Tile tile);

    /// <summary>胡牌或流局摊牌。</summary>
    void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles);

    /// <summary>单局结算结束。</summary>
    void OnRoundEnded(RoundResult result);

    /// <summary>整场对局结束。</summary>
    void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId);

    /// <summary>某座在线/宽限/托管/离线状态变化。</summary>
    void OnSeatStateChanged(byte seat, SeatState state);

    /// <summary>首轮四家连续打出同牌种且无人碰杠时触发跟庄结算提醒。</summary>
    void OnFirstRoundFollowDiscard(byte bankerSeat)
    {
    }

    /// <summary>某座第 4 副明副露落地，触发十二张落地承包锁定提醒。</summary>
    void OnTwelveCardsContractArmed(byte winnerSeat, byte payerSeat)
    {
    }

    /// <summary>某座宣告补杠（抢杠窗口前亮出第 4 张牌，供表现层先展示杠牌与动效）。</summary>
    void OnSupplementKongDeclared(byte seat, Tile tile)
    {
    }
}

/// <summary>空表现接收器：无头服务端与单测默认注入，全部回调无副作用。</summary>
public sealed class NullPresentationSink : IPresentationSink
{
    private NullPresentationSink()
    {
    }

    /// <summary>全局无状态单例。</summary>
    public static NullPresentationSink Instance { get; } = new();

    /// <inheritdoc />
    public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak)
    {
    }

    /// <inheritdoc />
    public void OnDealt(byte seat, IReadOnlyList<Tile> tiles)
    {
    }

    /// <inheritdoc />
    public void OnTurnStarted(byte seat, long deadlineTick)
    {
    }

    /// <inheritdoc />
    public void OnDrew(byte seat, Tile tile, ushort wallCount)
    {
    }

    /// <inheritdoc />
    public void OnDiscarded(byte seat, int slot, Tile tile)
    {
    }

    /// <inheritdoc />
    public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
    {
    }

    /// <inheritdoc />
    public void OnHorseRevealed(byte horseSeat, Tile tile)
    {
    }

    /// <inheritdoc />
    public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles)
    {
    }

    /// <inheritdoc />
    public void OnRoundEnded(RoundResult result)
    {
    }

    /// <inheritdoc />
    public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId)
    {
    }

    /// <inheritdoc />
    public void OnSeatStateChanged(byte seat, SeatState state)
    {
    }

    /// <inheritdoc />
    public void OnFirstRoundFollowDiscard(byte bankerSeat)
    {
    }

    /// <inheritdoc />
    public void OnTwelveCardsContractArmed(byte winnerSeat, byte payerSeat)
    {
    }

    /// <inheritdoc />
    public void OnSupplementKongDeclared(byte seat, Tile tile)
    {
    }
}

/// <summary>
/// 带追帧静默开关的表现接收器包装：<see cref="IsDetached"/> 为 <c>true</c>（<see cref="UiAttachMode.Detached"/>）期间
/// 抑制全部 13 个表现回调，切回 <c>false</c>（<see cref="UiAttachMode.Attached"/>）后恢复转发，不阻塞逻辑 tick。
/// </summary>
public sealed class DetachablePresentationSink : IPresentationSink
{
    private readonly IPresentationSink _inner;

    /// <summary>构造可静默包装器。</summary>
    /// <param name="inner">被包装的实际表现接收器。</param>
    /// <param name="initiallyDetached">初始是否处于静默态。</param>
    public DetachablePresentationSink(IPresentationSink inner, bool initiallyDetached = false)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        IsDetached = initiallyDetached;
    }

    /// <summary>当前是否处于追帧静默态。</summary>
    public bool IsDetached { get; private set; }

    /// <summary>显式设置静默开关。</summary>
    public void SetDetached(bool detached) => IsDetached = detached;

    /// <summary>按 <see cref="UiAttachMode"/> 切换静默态。</summary>
    public void ApplyUiAttachMode(UiAttachMode mode) => IsDetached = mode switch
    {
        UiAttachMode.Detached => true,
        UiAttachMode.Attached => false,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "未定义的 UiAttachMode。"),
    };

    /// <summary>应用一条 <see cref="SeatControlPayload"/>（追帧开关或座位状态变化）。</summary>
    public void ApplySeatControl(in SeatControlPayload control)
    {
        switch (control.ControlKind)
        {
            case SeatControlKind.UiAttachMode:
                ApplyUiAttachMode((UiAttachMode)control.Value);
                break;
            case SeatControlKind.SeatState:
                OnSeatStateChanged(control.Seat, (SeatState)control.Value);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(control), control.ControlKind, "未定义的 SeatControlKind。");
        }
    }

    /// <inheritdoc />
    public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak)
    {
        if (!IsDetached)
        {
            _inner.OnRoundStarted(roundNo, bankerSeat, wallCount, dealerStreak);
        }
    }

    /// <inheritdoc />
    public void OnDealt(byte seat, IReadOnlyList<Tile> tiles)
    {
        if (!IsDetached)
        {
            _inner.OnDealt(seat, tiles);
        }
    }

    /// <inheritdoc />
    public void OnTurnStarted(byte seat, long deadlineTick)
    {
        if (!IsDetached)
        {
            _inner.OnTurnStarted(seat, deadlineTick);
        }
    }

    /// <inheritdoc />
    public void OnDrew(byte seat, Tile tile, ushort wallCount)
    {
        if (!IsDetached)
        {
            _inner.OnDrew(seat, tile, wallCount);
        }
    }

    /// <inheritdoc />
    public void OnDiscarded(byte seat, int slot, Tile tile)
    {
        if (!IsDetached)
        {
            _inner.OnDiscarded(seat, slot, tile);
        }
    }

    /// <inheritdoc />
    public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
    {
        if (!IsDetached)
        {
            _inner.OnMeld(seat, kind, tiles, targetSeat);
        }
    }

    /// <inheritdoc />
    public void OnHorseRevealed(byte horseSeat, Tile tile)
    {
        if (!IsDetached)
        {
            _inner.OnHorseRevealed(horseSeat, tile);
        }
    }

    /// <inheritdoc />
    public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles)
    {
        if (!IsDetached)
        {
            _inner.OnTilesRevealed(seat, tiles);
        }
    }

    /// <inheritdoc />
    public void OnRoundEnded(RoundResult result)
    {
        if (!IsDetached)
        {
            _inner.OnRoundEnded(result);
        }
    }

    /// <inheritdoc />
    public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId)
    {
        if (!IsDetached)
        {
            _inner.OnGameEnded(totalScores, ranking, replayId);
        }
    }

    /// <inheritdoc />
    public void OnSeatStateChanged(byte seat, SeatState state)
    {
        if (!IsDetached)
        {
            _inner.OnSeatStateChanged(seat, state);
        }
    }

    /// <inheritdoc />
    public void OnFirstRoundFollowDiscard(byte bankerSeat)
    {
        if (!IsDetached)
        {
            _inner.OnFirstRoundFollowDiscard(bankerSeat);
        }
    }

    /// <inheritdoc />
    public void OnTwelveCardsContractArmed(byte winnerSeat, byte payerSeat)
    {
        if (!IsDetached)
        {
            _inner.OnTwelveCardsContractArmed(winnerSeat, payerSeat);
        }
    }

    /// <inheritdoc />
    public void OnSupplementKongDeclared(byte seat, Tile tile)
    {
        if (!IsDetached)
        {
            _inner.OnSupplementKongDeclared(seat, tile);
        }
    }
}
