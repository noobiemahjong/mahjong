using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Stream;

namespace Mahjong.Tests.Session.Support;

/// <summary>
/// 流层测试数据：为 13 个流事件各造一条字段齐全的未编码源事件。
/// 取值与既有 payload 金标同源（小端、紧排、无对齐），供 seq/批/可见性/历史用例共享，避免各文件各写一份。
/// </summary>
internal static class StreamTestData
{
    /// <summary>默认主座位：矩阵里作为「本座流」的座位。</summary>
    internal const byte DefaultSeat = 2;

    /// <summary>13 个事件种类的固定产出顺序（<see cref="StreamEventKind.Batch"/> 不产帧）。</summary>
    internal static StreamEventKind[] Kinds =>
    [
        StreamEventKind.Deal,
        StreamEventKind.HandSync,
        StreamEventKind.RoundStarted,
        StreamEventKind.TurnStarted,
        StreamEventKind.Drew,
        StreamEventKind.Discarded,
        StreamEventKind.Meld,
        StreamEventKind.RequestOpened,
        StreamEventKind.RequestClosed,
        StreamEventKind.RoundEnded,
        StreamEventKind.GameEnded,
        StreamEventKind.SeatStateChanged,
        StreamEventKind.HorseRevealed,
    ];

    /// <summary>为指定种类造一条源事件；<paramref name="seat"/> 同时作为主座位与请求座位。</summary>
    /// <param name="kind">流事件种类，不得为 <see cref="StreamEventKind.Batch"/>。</param>
    /// <param name="seat">主座位，默认 <see cref="DefaultSeat"/>。</param>
    /// <returns>字段按该种类的 payload 布局填满的源事件；seq 由调用方分配。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> 是 Batch 或未定义值。</exception>
    internal static StreamSourceEvent Create(StreamEventKind kind, byte seat = DefaultSeat) => kind switch
    {
        StreamEventKind.RoundStarted => new StreamSourceEvent
        {
            Kind = SessionEventKind.RoundStarted,
            RoundNo = 3,
            BankerSeat = 2,
            WallCount = 84,
            DealerStreak = 1,
        },
        StreamEventKind.TurnStarted => new StreamSourceEvent
        {
            Kind = SessionEventKind.TurnStarted,
            Seat = seat,
            DeadlineTick = 700,
        },
        StreamEventKind.Deal => new StreamSourceEvent
        {
            Kind = SessionEventKind.Deal,
            Seat = seat,
            TileIds = [1, 2, 3],
        },
        StreamEventKind.HandSync => new StreamSourceEvent
        {
            Kind = SessionEventKind.HandSync,
            Seat = seat,
            TileIds = [1, 2, 3],
        },
        StreamEventKind.Drew => new StreamSourceEvent
        {
            Kind = SessionEventKind.Drew,
            Seat = seat,
            TileId = 21,
            WallCount = 83,
        },
        StreamEventKind.Discarded => new StreamSourceEvent
        {
            Kind = SessionEventKind.Discarded,
            Seat = seat,
            Slot = 4,
            TileId16 = 21,
        },
        StreamEventKind.Meld => new StreamSourceEvent
        {
            Kind = SessionEventKind.Meld,
            Seat = seat,
            MeldKind = MeldKind.KongSupplement,
            TileIds = [17, 18, 19, 20],
            TargetSeat = byte.MaxValue,
        },
        StreamEventKind.RequestOpened => new StreamSourceEvent
        {
            Kind = SessionEventKind.RequestOpened,
            Request = new PendingRequest(7, seat, RequestKind.Discard, AllowedVerbs.Discard | AllowedVerbs.Kong, 615),
        },
        StreamEventKind.RequestClosed => new StreamSourceEvent
        {
            Kind = SessionEventKind.RequestClosed,
            Request = new PendingRequest(9, seat, RequestKind.Pong, AllowedVerbs.Pong | AllowedVerbs.Kong | AllowedVerbs.Pass, 300),
            Outcome = RequestOutcomeKind.Answered,
            Answer = new GameCommand(4, 15, seat, CommandVerb.Kong, 2, 21, 9),
        },
        StreamEventKind.RoundEnded => new StreamSourceEvent
        {
            Kind = SessionEventKind.RoundEnded,
            WinnerSeat = 2,
            Scores = [10, -5, -3, -2],
            ActionType = ScoreActionType.SelfDrawn | ScoreActionType.SevenPairs,
        },
        StreamEventKind.GameEnded => new StreamSourceEvent
        {
            Kind = SessionEventKind.GameEnded,
            Scores = [100, -20, -30, -50],
            Ranking = [0, 1, 2, 3],
            ReplayId = string.Empty,
        },
        StreamEventKind.SeatStateChanged => new StreamSourceEvent
        {
            Kind = SessionEventKind.SeatStateChanged,
            Seat = seat,
            State = 2,
        },
        StreamEventKind.HorseRevealed => new StreamSourceEvent
        {
            Kind = SessionEventKind.HorseRevealed,
            Seat = seat,
            TileId16 = 21,
        },
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "只有 13 个事件种类有测试数据。"),
    };

    /// <summary>按 <see cref="Kinds"/> 顺序造 13 条源事件并赋 tick = 序号（从 1 起）。</summary>
    /// <param name="source">目标源；为 null 时忽略。</param>
    /// <param name="tick">全部事件共用的 tick；为 null 时逐事件取 1..13。</param>
    /// <returns>追加后的整场源事件数。</returns>
    internal static int AppendAllKinds(FakeStreamSource source, long? tick = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        int index = 0;
        foreach (StreamEventKind kind in Kinds)
        {
            index++;
            StreamSourceEvent sourceEvent = Create(kind);
            sourceEvent.Tick = tick ?? index;
            source.Append(sourceEvent);
        }

        return source.Count;
    }
}
