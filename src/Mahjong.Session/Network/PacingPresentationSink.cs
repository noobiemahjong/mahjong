using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Session.Network;

/// <summary>
/// 服务端非阻塞表现节奏接收器：在开局发牌、碰/杠/补杠、跟庄/十二张落地等节点记录需要暂停的逻辑 tick 数，
/// 由 <see cref="TcpSessionHost"/> 的 <c>StepSession</c> 逐拍消费并跳过 <c>session.Step</c>，
/// 确保不阻塞宿主线程收发/心跳/多房调度，且不改动核心协议与回放格式。
/// </summary>
public sealed class PacingPresentationSink : IPresentationSink
{
    /// <summary>第 1 局开场定庄 + 发牌动画暂停时长（毫秒）。</summary>
    public const int FirstRoundStartPauseMs = 2600;

    /// <summary>后续局换庄/连庄 + 发牌动画暂停时长（毫秒）。</summary>
    public const int LaterRoundStartPauseMs = 2400;

    /// <summary>碰/杠/补杠技能特效暂停时长（毫秒）。</summary>
    public const int SkillPauseMs = 1200;

    /// <summary>首轮跟庄横幅暂停时长（毫秒）。</summary>
    public const int FollowDiscardBannerPauseMs = 1800;

    /// <summary>十二张落地横幅暂停时长（毫秒）。</summary>
    public const int TwelveCardsBannerPauseMs = 2000;

    private readonly int _tickRate;
    private int _pauseTicksRemaining;

    /// <summary>创建绑定指定逻辑 tick 率的节奏控制器。</summary>
    /// <param name="tickRate">逻辑 tick 率（Hz），必须至少为 1。</param>
    public PacingPresentationSink(int tickRate)
    {
        if (tickRate < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(tickRate), tickRate, "TickRate 必须至少为 1。");
        }

        _tickRate = tickRate;
    }

    /// <summary>当前剩余需暂停的逻辑 tick 数。</summary>
    public int PauseTicksRemaining => _pauseTicksRemaining;

    /// <summary>把毫秒时长向上取整换算为逻辑 tick 数（至少 1 tick）。</summary>
    public int ComputePauseTicks(int milliseconds)
    {
        if (milliseconds <= 0)
        {
            return 0;
        }

        long ticks = (((long)_tickRate * milliseconds) + 999) / 1000;
        if (ticks < 1)
        {
            ticks = 1;
        }

        return ticks > int.MaxValue ? int.MaxValue : (int)ticks;
    }

    /// <summary>若当前处于暂停窗口，消费 1 tick 并返回 <c>true</c>；否则返回 <c>false</c>。</summary>
    public bool TryConsumePauseTick()
    {
        if (_pauseTicksRemaining <= 0)
        {
            return false;
        }

        _pauseTicksRemaining--;
        return true;
    }

    /// <summary>清空剩余暂停计数。</summary>
    public void Reset() => _pauseTicksRemaining = 0;

    /// <inheritdoc />
    public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak) =>
        RequestPauseMs(roundNo == 1 ? FirstRoundStartPauseMs : LaterRoundStartPauseMs);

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
    public void OnSupplementKongDeclared(byte seat, Tile tile) => RequestPauseMs(SkillPauseMs);

    /// <inheritdoc />
    public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
    {
        if (kind != MeldKind.KongSupplement)
        {
            RequestPauseMs(SkillPauseMs);
        }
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
    public void OnFirstRoundFollowDiscard(byte bankerSeat) => RequestPauseMs(FollowDiscardBannerPauseMs);

    /// <inheritdoc />
    public void OnTwelveCardsContractArmed(byte winnerSeat, byte payerSeat) => RequestPauseMs(TwelveCardsBannerPauseMs);

    private void RequestPauseMs(int milliseconds)
    {
        int ticks = ComputePauseTicks(milliseconds);
        if (ticks > _pauseTicksRemaining)
        {
            _pauseTicksRemaining = ticks;
        }
    }
}
