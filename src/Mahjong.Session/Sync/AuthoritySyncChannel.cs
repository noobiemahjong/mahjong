using Mahjong.Core.Rules;

namespace Mahjong.Session.Sync;

/// <summary>
/// 权威端同步通道：将流程层产生的标量、牌面揭示、权威裁决与座位状态写入 <see cref="SyncStreamHub"/>，
/// 并同步返回真值供业务体继续执行。零时钟依赖、零线程阻塞。
/// </summary>
public sealed class AuthoritySyncChannel : ISyncChannel
{
    private readonly SyncStreamHub _hub;

    /// <summary>构造权威端同步通道。</summary>
    /// <param name="hub">六流同步中枢。</param>
    /// <param name="initialAuthorityTick">初始逻辑 tick，不得为负。</param>
    /// <exception cref="ArgumentNullException"><paramref name="hub"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="initialAuthorityTick"/> 为负。</exception>
    public AuthoritySyncChannel(SyncStreamHub hub, long initialAuthorityTick = 0)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentOutOfRangeException.ThrowIfNegative(initialAuthorityTick);
        _hub = hub;
        CurrentAuthorityTick = initialAuthorityTick;
    }

    /// <inheritdoc />
    public bool IsAuthority => true;

    /// <inheritdoc />
    public long CurrentAuthorityTick { get; private set; }

    /// <summary>更新当前权威逻辑 tick（单调非降）。</summary>
    /// <param name="tick">当前逻辑 tick。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tick"/> 小于当前权威 tick。</exception>
    public void SetAuthorityTick(long tick)
    {
        if (tick < CurrentAuthorityTick)
        {
            throw new ArgumentOutOfRangeException(
                nameof(tick),
                tick,
                $"权威 tick 不得回退：当前 {CurrentAuthorityTick}，传入 {tick}。");
        }

        CurrentAuthorityTick = tick;
        _hub.SetAuthorityTick(tick);
    }

    /// <inheritdoc />
    public bool TrySyncValue(SyncTag tag, long authorityValue, out long value)
    {
        if (tag is not (SyncTag.Banker or SyncTag.ReplaySeed))
        {
            throw new ArgumentOutOfRangeException(nameof(tag), tag, "SyncTag 不在闭集范围内。");
        }

        var payload = new SyncValuePayload(tag, authorityValue, CurrentAuthorityTick);
        _hub.PublishSyncValue(payload);
        value = authorityValue;
        return true;
    }

    /// <inheritdoc />
    public bool TrySyncReveal(
        ZoneKind zone,
        byte seat,
        int slot,
        Tile authorityTile,
        RevealReason reason,
        byte? privateViewerSeat,
        out Tile resolvedTile)
    {
        if (authorityTile.IsUnknown)
        {
            throw new ArgumentException("权威端揭示不得传入 Tile.Unknown。", nameof(authorityTile));
        }

        if ((uint)slot > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "槽位超出 ushort 范围。");
        }

        if (!IsDefinedRevealReason(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "未定义的揭示原因。");
        }

        var payload = new CardRevealPayload(zone, seat, (ushort)slot, authorityTile.Id, reason);
        _hub.PublishCardReveal(payload, privateViewerSeat);
        resolvedTile = authorityTile;
        return true;
    }

    /// <inheritdoc />
    public bool TrySyncRevealWithSlot(
        ZoneKind zone,
        byte seat,
        int authoritySlot,
        Tile authorityTile,
        RevealReason reason,
        out int resolvedSlot,
        out Tile resolvedTile)
    {
        TrySyncReveal(zone, seat, authoritySlot, authorityTile, reason, privateViewerSeat: null, out resolvedTile);
        resolvedSlot = authoritySlot;
        return true;
    }

    /// <inheritdoc />
    public bool TrySyncAnswer(long decisionId, in ActionAnswerPayload? authorityAnswer, out ActionAnswerPayload resolvedAnswer)
    {
        if (authorityAnswer is not ActionAnswerPayload answer)
        {
            throw new ArgumentNullException(nameof(authorityAnswer), "权威端必须提供非空的裁决答案。");
        }

        if (answer.DecisionId != decisionId)
        {
            throw new ArgumentException(
                $"权威答案 DecisionId={answer.DecisionId} 与当前决策点 {decisionId} 不一致。",
                nameof(authorityAnswer));
        }

        if (answer.AuthorityTick > CurrentAuthorityTick)
        {
            CurrentAuthorityTick = answer.AuthorityTick;
            _hub.SetAuthorityTick(answer.AuthorityTick);
        }

        _hub.PublishActionAnswer(answer);
        resolvedAnswer = answer;
        return true;
    }

    /// <inheritdoc />
    public void PublishSeatState(byte seat, SeatState state) => _hub.PublishSeatState(seat, state);

    /// <inheritdoc />
    public bool TryDequeueSeatControl(out SeatControlPayload control)
    {
        control = default;
        return false;
    }

    private static bool IsDefinedRevealReason(RevealReason reason) => reason switch
    {
        RevealReason.Deal
            or RevealReason.Draw
            or RevealReason.KongDraw
            or RevealReason.Discard
            or RevealReason.MeldMaterial
            or RevealReason.Horse
            or RevealReason.Showdown
            or RevealReason.JokerIndicator => true,
        _ => false,
    };
}
