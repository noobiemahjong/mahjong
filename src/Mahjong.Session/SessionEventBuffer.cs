using System.Text;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session.Stream;

namespace Mahjong.Session;

/// <summary>
/// 会话事件缓冲：按产出顺序保存整场未编码源事件，向六条流提供只读源序列；
/// Drain 按 viewer 映射到对应的流，并只推进该 viewer 自己的游标。
/// seq 在 Emit 时从 1 单调分配、不重复；Tick 保留产出时的逻辑 tick。
/// 可见性只由流层按各自策略决定：Deal/HandSync/Drew 只对本座与全景给出牌 id，其他视角只给数量或 -1；
/// RequestOpened 只投目标座与全景（不可见时整帧不产）；Reveal 与 HandCount 是公开事件，六条流编码出相同字节。
/// 实例非线程安全；无静态可变状态。
/// </summary>
internal sealed class SessionEventBuffer : IStreamEventSource
{
    /// <summary>全景视图的 viewer 值。</summary>
    private const byte FullViewSeat = 255;

    /// <summary>viewer 游标数：四个座位加全景。</summary>
    private const int ViewerCursorCount = 5;

    /// <summary>全景游标在 <see cref="_lastDrainedSeq"/> 中的下标。</summary>
    private const int PanoramaCursorIndex = 4;

    private readonly List<StreamSourceEvent> _source = [];
    private readonly long[] _lastDrainedSeq = new long[ViewerCursorCount];
    private readonly SessionStreamFactory _streams;
    private long _nextSeq = 1;
    private long _recordedSeq;

    /// <summary>创建缓冲并装配六条流的工厂；不产事件。</summary>
    internal SessionEventBuffer()
    {
        _streams = new SessionStreamFactory(this);
    }

    /// <inheritdoc />
    public IReadOnlyList<StreamSourceEvent> Events => _source;

    /// <summary>本会话的六条流：四条座位流、一条观战流与一条全景流；构造后非 null。</summary>
    internal ISessionStreamFactory Streams => _streams;

    /// <summary>录制帧接收口；非 null 时每次追加源事件都把全景流新帧交给它。失败处置由接收方负责，本类不吞异常。</summary>
    internal Action<StreamFrame>? FrameSink { get; set; }

    /// <summary>记录一局开始事件。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="roundNo">局号 1–8。</param>
    /// <param name="bankerSeat">庄家座位 0–3。</param>
    /// <param name="wallCount">发牌后牌墙张数。</param>
    /// <param name="dealerStreak">本局连庄次数，载荷第 5 字节。</param>
    public void EmitRoundStarted(long tick, byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.RoundStarted,
            Tick = tick,
            RoundNo = roundNo,
            BankerSeat = bankerSeat,
            WallCount = wallCount,
            DealerStreak = dealerStreak,
        });

    /// <summary>记录回合开始事件。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="seat">回合座位 0–3。</param>
    /// <param name="deadlineTick">本回合截止 tick。</param>
    public void EmitTurnStarted(long tick, byte seat, long deadlineTick) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.TurnStarted,
            Tick = tick,
            Seat = seat,
            DeadlineTick = deadlineTick,
        });

    /// <summary>记录发牌事件；<c>count</c> 取 <paramref name="tiles"/> 的张数。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="tiles">该座位的起手牌。</param>
    /// <exception cref="ArgumentNullException"><paramref name="tiles"/> 为 null。</exception>
    /// <exception cref="ArgumentException">张数超过 255。</exception>
    public void EmitDeal(long tick, byte seat, IReadOnlyList<Tile> tiles) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.Deal,
            Tick = tick,
            Seat = seat,
            TileIds = CopyTileIds(tiles),
        });

    /// <summary>记录手牌全量同步事件；<c>count</c> 取 <paramref name="tiles"/> 的张数。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="tiles">该座位的当前手牌。</param>
    /// <exception cref="ArgumentNullException"><paramref name="tiles"/> 为 null。</exception>
    /// <exception cref="ArgumentException">张数超过 255。</exception>
    public void EmitHandSync(long tick, byte seat, IReadOnlyList<Tile> tiles) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.HandSync,
            Tick = tick,
            Seat = seat,
            TileIds = CopyTileIds(tiles),
        });

    /// <summary>记录摸牌事件。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="seat">摸牌座位 0–3。</param>
    /// <param name="tileId">物理牌 id。</param>
    /// <param name="wallCount">摸牌后牌墙张数。</param>
    public void EmitDrew(long tick, byte seat, int tileId, ushort wallCount) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.Drew,
            Tick = tick,
            Seat = seat,
            TileId = tileId,
            WallCount = wallCount,
        });

    /// <summary>记录出牌事件。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="seat">出牌座位 0–3。</param>
    /// <param name="slot">弃牌区槽位。</param>
    /// <param name="tileId">物理牌 id。</param>
    public void EmitDiscarded(long tick, byte seat, ushort slot, ushort tileId) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.Discarded,
            Tick = tick,
            Seat = seat,
            Slot = slot,
            TileId16 = tileId,
        });

    /// <summary>记录副露事件。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="seat">副露座位 0–3。</param>
    /// <param name="kind">副露种类。</param>
    /// <param name="tiles">组成副露的牌。</param>
    /// <param name="targetSeat">被取弃牌的座位 0–3；暗杠/补杠为 255。</param>
    /// <exception cref="ArgumentNullException"><paramref name="tiles"/> 为 null。</exception>
    /// <exception cref="ArgumentException">张数超过 255。</exception>
    public void EmitMeld(long tick, byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.Meld,
            Tick = tick,
            Seat = seat,
            MeldKind = kind,
            TileIds = CopyTileIds(tiles),
            TargetSeat = targetSeat,
        });

    /// <summary>记录请求打开事件。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="request">打开的请求。</param>
    public void EmitRequestOpened(long tick, PendingRequest request) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.RequestOpened,
            Tick = tick,
            Request = request,
        });

    /// <summary>
    /// 记录请求结算事件。Answered 时 payload 携带 5 字节实际应答命令，其余种类为 0 字节。
    /// </summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="request">被结算的请求。</param>
    /// <param name="outcome">结算种类。</param>
    /// <param name="answer">Answered 时的实际应答命令；Cancelled/TimedOut 必须为 null。</param>
    /// <exception cref="ArgumentException"><paramref name="outcome"/> 为 Answered 但 <paramref name="answer"/> 为 null：
    /// 拒绝写入，避免产出读取器会拒绝的 payload。</exception>
    public void EmitRequestClosed(long tick, PendingRequest request, RequestOutcomeKind outcome, GameCommand? answer)
    {
        if (outcome == RequestOutcomeKind.Answered && answer is null)
        {
            throw new ArgumentException(
                "Answered 的 RequestClosed 必须携带实际应答命令。",
                nameof(answer));
        }

        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.RequestClosed,
            Tick = tick,
            Request = request,
            Outcome = outcome,
            Answer = answer,
        });
    }

    /// <summary>记录一局结束事件。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="winnerSeat">赢家座位 0–3；-1 表示流局。</param>
    /// <param name="scoreDelta">4 个座位的本局净变化，下标即座位号。</param>
    /// <param name="actionType">本局计分动作聚合。</param>
    /// <exception cref="ArgumentNullException"><paramref name="scoreDelta"/> 为 null。</exception>
    /// <exception cref="ArgumentException"><paramref name="scoreDelta"/> 长度不是 4。</exception>
    public void EmitRoundEnded(long tick, sbyte winnerSeat, IReadOnlyList<short> scoreDelta, ScoreActionType actionType) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.RoundEnded,
            Tick = tick,
            WinnerSeat = winnerSeat,
            Scores = CopyScores(scoreDelta, nameof(scoreDelta)),
            ActionType = actionType,
        });

    /// <summary>记录整场结束事件。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="totalScores">4 个座位的累计总分，下标即座位号。</param>
    /// <param name="ranking">长度 4 的座位名次，值必须在 0–3。</param>
    /// <param name="replayId">回放 id；未装配录制器为空字符串。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    /// <exception cref="ArgumentException">分数或名次长度不是 4、名次座位越界、或 replayId 的 UTF-8 超过 255 字节。</exception>
    public void EmitGameEnded(long tick, IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId)
    {
        ArgumentNullException.ThrowIfNull(replayId);
        byte[] rankingCopy = CopyRanking(ranking);
        byte[] replayBytes = Encoding.UTF8.GetBytes(replayId);
        if (replayBytes.Length > byte.MaxValue)
        {
            throw new ArgumentException("replayId 的 UTF-8 长度不得超过 255 字节。", nameof(replayId));
        }

        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.GameEnded,
            Tick = tick,
            Scores = CopyScores(totalScores, nameof(totalScores)),
            Ranking = rankingCopy,
            ReplayId = replayId,
        });
    }

    /// <summary>记录座位状态变化事件。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="state">状态编码：0 Online、1 Grace、2 Bot、3 Offline。</param>
    public void EmitSeatStateChanged(long tick, byte seat, byte state) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.SeatStateChanged,
            Tick = tick,
            Seat = seat,
            State = state,
        });

    /// <summary>记录摊牌事件；公开事件，六条流同载荷，不做可见性降级。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="seat">摊牌座位 0–3。</param>
    /// <param name="tiles">该座位的当前手牌。</param>
    /// <exception cref="ArgumentNullException"><paramref name="tiles"/> 为 null。</exception>
    /// <exception cref="ArgumentException">张数超过 255。</exception>
    public void EmitReveal(long tick, byte seat, IReadOnlyList<Tile> tiles) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.Reveal,
            Tick = tick,
            Seat = seat,
            TileIds = CopyTileIds(tiles),
        });

    /// <summary>记录手牌张数事件；公开事件，六条流同载荷（2 字节）。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="count">该座位当前手牌张数。</param>
    public void EmitHandCount(long tick, byte seat, byte count) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.HandCount,
            Tick = tick,
            Seat = seat,
            HandCount = count,
        });

    /// <summary>记录翻马事件；公开事件，编码不按 viewer 过滤。</summary>
    /// <param name="tick">产出 tick。</param>
    /// <param name="horseSeat">马牌座位 0–3。</param>
    /// <param name="tileId">马牌的物理牌 id 1–136。</param>
    public void EmitHorseRevealed(long tick, byte horseSeat, ushort tileId) =>
        Add(new StreamSourceEvent
        {
            Kind = SessionEventKind.HorseRevealed,
            Tick = tick,
            Seat = horseSeat,
            TileId16 = tileId,
        });

    /// <summary>
    /// 增量读取：把 viewer 对应流中 seq 大于该 viewer 游标的事件返回，并把游标推进到该流可读到的最大 seq。
    /// 只推进被读取 viewer 的游标：同一 viewer 第二次为空，不同 viewer 各自独立。
    /// </summary>
    /// <param name="viewerSeat">观察座位 0–3，或 255 表示全景。</param>
    /// <returns>按产出顺序排列的事件快照；不返回 null。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="viewerSeat"/> 不在 0–3 且不等于 255。</exception>
    public IReadOnlyList<SessionEvent> Drain(byte viewerSeat)
    {
        if (viewerSeat is not (0 or 1 or 2 or 3) && viewerSeat != FullViewSeat)
        {
            throw new ArgumentOutOfRangeException(
                nameof(viewerSeat),
                viewerSeat,
                "viewer 必须是 0–3 或 255。");
        }

        int cursorIndex = viewerSeat == FullViewSeat ? PanoramaCursorIndex : viewerSeat;
        ISessionStream stream = viewerSeat == FullViewSeat
            ? _streams.ForPanorama()
            : _streams.ForSeat(viewerSeat);
        IReadOnlyList<StreamFrame> frames = stream.Drain(_lastDrainedSeq[cursorIndex]);
        _lastDrainedSeq[cursorIndex] = stream.LastSeq;

        if (frames.Count == 0)
        {
            return Array.Empty<SessionEvent>();
        }

        SessionEvent[] events = new SessionEvent[frames.Count];
        for (int index = 0; index < frames.Count; index++)
        {
            StreamFrame frame = frames[index];
            events[index] = new SessionEvent(
                frame.Seq,
                frame.Tick,
                StreamKindMap.ToSession(frame.Kind),
                frame.Payload);
        }

        return Array.AsReadOnly(events);
    }

    /// <summary>追加一条源事件并分配 seq；装配录制器时把全景流新帧立即交给接收口。</summary>
    private void Add(StreamSourceEvent sourceEvent)
    {
        sourceEvent.Seq = _nextSeq++;
        _source.Add(sourceEvent);

        Action<StreamFrame>? sink = FrameSink;
        if (sink is null)
        {
            return;
        }

        IReadOnlyList<StreamFrame> frames = _streams.ForPanorama().Drain(_recordedSeq);
        foreach (StreamFrame frame in frames)
        {
            sink(frame);
            _recordedSeq = frame.Seq;
        }
    }

    private static ushort[] CopyTileIds(IReadOnlyList<Tile> tiles)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        if (tiles.Count > byte.MaxValue)
        {
            throw new ArgumentException("单个事件的牌张数不得超过 255。", nameof(tiles));
        }

        ushort[] tileIds = new ushort[tiles.Count];
        for (int index = 0; index < tileIds.Length; index++)
        {
            tileIds[index] = tiles[index].Id;
        }

        return tileIds;
    }

    private static short[] CopyScores(IReadOnlyList<short> scores, string paramName)
    {
        ArgumentNullException.ThrowIfNull(scores);
        if (scores.Count != GameState.PlayerCount)
        {
            throw new ArgumentException($"分数序列必须包含 {GameState.PlayerCount} 个座位。", paramName);
        }

        short[] copy = new short[scores.Count];
        for (int index = 0; index < copy.Length; index++)
        {
            copy[index] = scores[index];
        }

        return copy;
    }

    private static byte[] CopyRanking(IReadOnlyList<byte> ranking)
    {
        ArgumentNullException.ThrowIfNull(ranking);
        if (ranking.Count != GameState.PlayerCount)
        {
            throw new ArgumentException($"名次序列必须包含 {GameState.PlayerCount} 个座位。", nameof(ranking));
        }

        byte[] copy = new byte[ranking.Count];
        for (int index = 0; index < copy.Length; index++)
        {
            byte seat = ranking[index];
            if (seat >= GameState.PlayerCount)
            {
                throw new ArgumentException($"名次中的座位 {seat} 越界。", nameof(ranking));
            }

            copy[index] = seat;
        }

        return copy;
    }
}
