namespace Mahjong.Session.Stream;

/// <summary>
/// 会话事件种类与流层事件种类的双向映射：15 个事件一一对应，<see cref="StreamEventKind.Batch"/> 没有映射。
/// </summary>
internal static class StreamKindMap
{
    /// <summary>会话事件种类转流层种类。</summary>
    /// <param name="kind">会话事件种类。</param>
    /// <returns>同名对应的流层种类（两域数值不同）。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> 不是已定义的事件种类。</exception>
    internal static StreamEventKind ToStream(SessionEventKind kind) => kind switch
    {
        SessionEventKind.RoundStarted => StreamEventKind.RoundStarted,
        SessionEventKind.TurnStarted => StreamEventKind.TurnStarted,
        SessionEventKind.Deal => StreamEventKind.Deal,
        SessionEventKind.HandSync => StreamEventKind.HandSync,
        SessionEventKind.Drew => StreamEventKind.Drew,
        SessionEventKind.Discarded => StreamEventKind.Discarded,
        SessionEventKind.Meld => StreamEventKind.Meld,
        SessionEventKind.RequestOpened => StreamEventKind.RequestOpened,
        SessionEventKind.RequestClosed => StreamEventKind.RequestClosed,
        SessionEventKind.RoundEnded => StreamEventKind.RoundEnded,
        SessionEventKind.GameEnded => StreamEventKind.GameEnded,
        SessionEventKind.SeatStateChanged => StreamEventKind.SeatStateChanged,
        SessionEventKind.HorseRevealed => StreamEventKind.HorseRevealed,
        SessionEventKind.Reveal => StreamEventKind.Reveal,
        SessionEventKind.HandCount => StreamEventKind.HandCount,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "未定义的会话事件种类。"),
    };

    /// <summary>流层种类还原会话事件种类。</summary>
    /// <param name="kind">流层种类。</param>
    /// <returns>同名对应的会话事件种类（两域数值不同）。</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="kind"/> 是 <see cref="StreamEventKind.Batch"/> 或未定义值：封包标记不对应会话事件。
    /// </exception>
    internal static SessionEventKind ToSession(StreamEventKind kind) => kind switch
    {
        StreamEventKind.RoundStarted => SessionEventKind.RoundStarted,
        StreamEventKind.TurnStarted => SessionEventKind.TurnStarted,
        StreamEventKind.Deal => SessionEventKind.Deal,
        StreamEventKind.HandSync => SessionEventKind.HandSync,
        StreamEventKind.Drew => SessionEventKind.Drew,
        StreamEventKind.Discarded => SessionEventKind.Discarded,
        StreamEventKind.Meld => SessionEventKind.Meld,
        StreamEventKind.RequestOpened => SessionEventKind.RequestOpened,
        StreamEventKind.RequestClosed => SessionEventKind.RequestClosed,
        StreamEventKind.RoundEnded => SessionEventKind.RoundEnded,
        StreamEventKind.GameEnded => SessionEventKind.GameEnded,
        StreamEventKind.SeatStateChanged => SessionEventKind.SeatStateChanged,
        StreamEventKind.HorseRevealed => SessionEventKind.HorseRevealed,
        StreamEventKind.Reveal => SessionEventKind.Reveal,
        StreamEventKind.HandCount => SessionEventKind.HandCount,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "封包标记或未定义种类没有会话事件对应。"),
    };
}