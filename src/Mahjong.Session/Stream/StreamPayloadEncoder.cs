using System.Buffers.Binary;
using System.Text;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;

namespace Mahjong.Session.Stream;

/// <summary>
/// 源事件到 payload 的唯一编码入口：小端、按序紧排、无对齐，字节布局与会话事件 payload 表逐字节一致。
/// 只有 <see cref="SessionEventKind.Deal"/>、<see cref="SessionEventKind.HandSync"/>、<see cref="SessionEventKind.Drew"/>
/// 三条分支读可见性，判据一律是 <see cref="VisibilityPolicy.CanSeeTileOf"/>；其余分支对六条流产出的字节相同。
/// 每次调用返回新数组，可由调用方独占缓存。
/// </summary>
internal static class StreamPayloadEncoder
{
    /// <summary>按源事件的种类编码 payload。</summary>
    /// <param name="sourceEvent">未编码源事件。</param>
    /// <param name="policy">目标流的可见性策略。</param>
    /// <returns>payload 字节；长度由种类与内容决定。</returns>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    /// <exception cref="InvalidOperationException">事件种类没有编码分支。</exception>
    internal static byte[] Encode(StreamSourceEvent sourceEvent, VisibilityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(sourceEvent);
        ArgumentNullException.ThrowIfNull(policy);

        return sourceEvent.Kind switch
        {
            SessionEventKind.RoundStarted => EncodeRoundStarted(sourceEvent),
            SessionEventKind.TurnStarted => EncodeTurnStarted(sourceEvent),
            SessionEventKind.Deal => EncodeHand(sourceEvent, policy),
            SessionEventKind.HandSync => EncodeHand(sourceEvent, policy),
            SessionEventKind.Drew => EncodeDrew(sourceEvent, policy),
            SessionEventKind.Discarded => EncodeDiscarded(sourceEvent),
            SessionEventKind.Meld => EncodeMeld(sourceEvent),
            SessionEventKind.RequestOpened => EncodeRequestOpened(sourceEvent),
            SessionEventKind.RequestClosed => EncodeRequestClosed(sourceEvent),
            SessionEventKind.RoundEnded => EncodeRoundEnded(sourceEvent),
            SessionEventKind.GameEnded => EncodeGameEnded(sourceEvent),
            SessionEventKind.SeatStateChanged => EncodeSeatStateChanged(sourceEvent),
            SessionEventKind.HorseRevealed => EncodeHorseRevealed(sourceEvent),
            SessionEventKind.Reveal => EncodeReveal(sourceEvent),
            SessionEventKind.HandCount => EncodeHandCount(sourceEvent),
            _ => throw new InvalidOperationException($"未定义的事件种类 {sourceEvent.Kind}。"),
        };
    }

    private static byte[] EncodeRoundStarted(StreamSourceEvent sourceEvent)
    {
        byte[] payload = new byte[5];
        payload[0] = sourceEvent.RoundNo;
        payload[1] = sourceEvent.BankerSeat;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2, 2), sourceEvent.WallCount);
        payload[4] = sourceEvent.DealerStreak;
        return payload;
    }

    private static byte[] EncodeTurnStarted(StreamSourceEvent sourceEvent)
    {
        byte[] payload = new byte[9];
        payload[0] = sourceEvent.Seat;
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(1, 8), sourceEvent.DeadlineTick);
        return payload;
    }

    private static byte[] EncodeHand(StreamSourceEvent sourceEvent, VisibilityPolicy policy)
    {
        ushort[] tileIds = sourceEvent.TileIds ?? [];
        return policy.CanSeeTileOf(sourceEvent.Seat)
            ? EncodeHandTiles(sourceEvent.Seat, tileIds)
            : EncodeHandCountOnly(sourceEvent.Seat, (byte)tileIds.Length);
    }

    /// <summary>摊牌编码：公开事件，六条流同字节，不读可见性。</summary>
    /// <param name="sourceEvent">种类为 <see cref="SessionEventKind.Reveal"/> 的源事件。</param>
    /// <returns><c>seat u8, count u8, (tileId u16)[]</c>。</returns>
    internal static byte[] EncodeReveal(StreamSourceEvent sourceEvent)
    {
        ArgumentNullException.ThrowIfNull(sourceEvent);
        return EncodeHandTiles(sourceEvent.Seat, sourceEvent.TileIds ?? []);
    }

    /// <summary>手牌张数编码：2 字节 <c>seat u8, count u8</c>，与发牌类事件的降级形态同布局。</summary>
    /// <param name="sourceEvent">种类为 <see cref="SessionEventKind.HandCount"/> 的源事件。</param>
    /// <returns><c>seat u8, count u8</c>。</returns>
    internal static byte[] EncodeHandCount(StreamSourceEvent sourceEvent)
    {
        ArgumentNullException.ThrowIfNull(sourceEvent);
        return EncodeHandCountOnly(sourceEvent.Seat, sourceEvent.HandCount);
    }

    /// <summary>手牌全量形态：<c>seat u8, count u8, (tileId u16)[]</c>；发牌、手牌同步与摊牌共用。</summary>
    private static byte[] EncodeHandTiles(byte seat, ushort[] tileIds)
    {
        byte[] payload = new byte[2 + (tileIds.Length * 2)];
        payload[0] = seat;
        payload[1] = (byte)tileIds.Length;
        for (int index = 0; index < tileIds.Length; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2 + (index * 2), 2), tileIds[index]);
        }

        return payload;
    }

    /// <summary>手牌降级形态：<c>seat u8, count u8</c>；发牌类事件的不可见编码与手牌张数事件共用。</summary>
    private static byte[] EncodeHandCountOnly(byte seat, byte count) => [seat, count];

    private static byte[] EncodeDrew(StreamSourceEvent sourceEvent, VisibilityPolicy policy)
    {
        byte[] payload = new byte[7];
        payload[0] = sourceEvent.Seat;
        BinaryPrimitives.WriteInt32LittleEndian(
            payload.AsSpan(1, 4),
            policy.CanSeeTileOf(sourceEvent.Seat) ? sourceEvent.TileId : -1);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(5, 2), sourceEvent.WallCount);
        return payload;
    }

    private static byte[] EncodeDiscarded(StreamSourceEvent sourceEvent)
    {
        byte[] payload = new byte[5];
        payload[0] = sourceEvent.Seat;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(1, 2), sourceEvent.Slot);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(3, 2), sourceEvent.TileId16);
        return payload;
    }

    private static byte[] EncodeMeld(StreamSourceEvent sourceEvent)
    {
        ushort[] tileIds = sourceEvent.TileIds ?? [];
        byte[] payload = new byte[4 + (tileIds.Length * 2)];
        payload[0] = sourceEvent.Seat;
        payload[1] = (byte)sourceEvent.MeldKind;
        payload[2] = (byte)tileIds.Length;
        for (int index = 0; index < tileIds.Length; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(3 + (index * 2), 2), tileIds[index]);
        }

        payload[3 + (tileIds.Length * 2)] = sourceEvent.TargetSeat;
        return payload;
    }

    private static byte[] EncodeRequestOpened(StreamSourceEvent sourceEvent)
    {
        PendingRequest request = sourceEvent.Request;
        byte[] payload = new byte[20];
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(0, 8), request.RequestId);
        payload[8] = request.Seat;
        payload[9] = (byte)request.Kind;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(10, 2), (ushort)request.Allowed);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(12, 8), request.DeadlineTick);
        return payload;
    }

    private static byte[] EncodeRequestClosed(StreamSourceEvent sourceEvent)
    {
        PendingRequest request = sourceEvent.Request;
        bool hasAnswer = sourceEvent.Outcome == RequestOutcomeKind.Answered && sourceEvent.Answer.HasValue;
        byte[] payload = new byte[11 + (hasAnswer ? 5 : 0)];
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(0, 8), request.RequestId);
        payload[8] = (byte)sourceEvent.Outcome;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(9, 2), hasAnswer ? (ushort)5 : (ushort)0);
        if (hasAnswer)
        {
            GameCommand answer = sourceEvent.Answer.GetValueOrDefault();
            payload[11] = (byte)answer.Verb;
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(12, 2), (ushort)answer.Slot);
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(14, 2), answer.CardId);
        }

        return payload;
    }

    private static byte[] EncodeRoundEnded(StreamSourceEvent sourceEvent)
    {
        short[] scores = sourceEvent.Scores ?? [];
        byte[] payload = new byte[19];
        payload[0] = unchecked((byte)sourceEvent.WinnerSeat);
        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(1 + (seat * 4), 4), scores[seat]);
        }

        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(17, 2), (ushort)sourceEvent.ActionType);
        return payload;
    }

    private static byte[] EncodeGameEnded(StreamSourceEvent sourceEvent)
    {
        short[] scores = sourceEvent.Scores ?? [];
        byte[] ranking = sourceEvent.Ranking ?? [];
        byte[] replayBytes = Encoding.UTF8.GetBytes(sourceEvent.ReplayId ?? string.Empty);
        byte[] payload = new byte[21 + replayBytes.Length];
        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(seat * 4, 4), scores[seat]);
        }

        for (int index = 0; index < GameState.PlayerCount; index++)
        {
            payload[16 + index] = ranking[index];
        }

        payload[20] = (byte)replayBytes.Length;
        replayBytes.CopyTo(payload, 21);
        return payload;
    }

    private static byte[] EncodeSeatStateChanged(StreamSourceEvent sourceEvent) => [sourceEvent.Seat, sourceEvent.State];

    private static byte[] EncodeHorseRevealed(StreamSourceEvent sourceEvent)
    {
        byte[] payload = new byte[3];
        payload[0] = sourceEvent.Seat;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(1, 2), sourceEvent.TileId16);
        return payload;
    }
}
