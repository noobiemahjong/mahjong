using Mahjong.Core.Rules;

namespace Mahjong.Session.Sync;

/// <summary>同步流的观察视角种类。</summary>
public enum SyncStreamViewerKind : byte
{
    /// <summary>座位视角（0–3）：可见本座私有揭示与全部公开记录。</summary>
    Seat = 0,

    /// <summary>身份盲观战视角：仅可见公开记录，看不到任何座位的私有手牌揭示。</summary>
    Spectator = 1,

    /// <summary>全景视角（255）：可见四座全部私有与公开记录，供回放录制与全知观战。</summary>
    Panorama = 2,
}

/// <summary>同步流观察视角标识，统一封装可见性判定。</summary>
/// <param name="Kind">视角种类。</param>
/// <param name="Seat">座位视角时为 0–3；观战与全景为 <see cref="PanoramaSeat"/>（255）。</param>
public readonly record struct SyncStreamViewer(SyncStreamViewerKind Kind, byte Seat)
{
    /// <summary>全景与无座位视角的保留座位号（255）。</summary>
    public const byte PanoramaSeat = 255;

    /// <summary>身份盲观战视角。</summary>
    public static SyncStreamViewer Spectator => new(SyncStreamViewerKind.Spectator, PanoramaSeat);

    /// <summary>全景视角（255）。</summary>
    public static SyncStreamViewer Panorama => new(SyncStreamViewerKind.Panorama, PanoramaSeat);

    /// <summary>构造指定座位（0–3）的视角。</summary>
    public static SyncStreamViewer ForSeat(byte seat)
    {
        if (seat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须在 0–3。");
        }

        return new SyncStreamViewer(SyncStreamViewerKind.Seat, seat);
    }

    /// <summary>
    /// 判定本视角是否可见某次 <see cref="SyncKind.CardReveal"/>：
    /// 公开揭示（<paramref name="privateViewerSeat"/> 为 <c>null</c>）全视角可见；
    /// 私有揭示仅目标座位与全景视角可见。
    /// </summary>
    public bool CanSeeReveal(byte? privateViewerSeat)
    {
        if (privateViewerSeat is null)
        {
            return true;
        }

        return Kind switch
        {
            SyncStreamViewerKind.Panorama => true,
            SyncStreamViewerKind.Seat => Seat == privateViewerSeat.Value,
            _ => false,
        };
    }
}

/// <summary>
/// 单条视角同步流：独立维护从 1 开始严格连续递增的 <see cref="SyncRecord.Seq"/>，支持无破坏性增量与全量读取。
/// 实例非线程安全，只在会话逻辑线程使用。
/// </summary>
public interface ISyncStream
{
    /// <summary>本流的观察视角。</summary>
    SyncStreamViewer Viewer { get; }

    /// <summary>本流已分配的最大序号；空流为 0，存活期内每次入流严格加 1。</summary>
    long LastSeq { get; }

    /// <summary>读取序号大于 <paramref name="fromSeqExclusive"/> 的记录，按序号升序返回只读快照。</summary>
    /// <param name="fromSeqExclusive">已消费序号；0 表示从头读。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fromSeqExclusive"/> 为负。</exception>
    IReadOnlyList<SyncRecord> Drain(long fromSeqExclusive);

    /// <summary>读取序号不小于 <paramref name="seqInclusive"/> 的记录，用于整场重放。</summary>
    /// <param name="seqInclusive">起始序号（含入参）；1 或更小表示从第 1 条起。</param>
    IReadOnlyList<SyncRecord> GetRecordsFrom(long seqInclusive);
}

/// <summary>
/// 六流同步中枢：装配 4 条座位流（0–3）、1 条身份盲观战流与 1 条全景流（255）。
/// 每条流独立维护从 1 开始严格连续的 <see cref="SyncRecord.Seq"/>，私有 <see cref="SyncKind.CardReveal"/>
/// 仅写入目标座位流与全景流，杜绝任何合法跳号。
/// </summary>
public sealed class SyncStreamHub
{
    private readonly SyncStream[] _seatStreams;
    private readonly SyncStream _spectatorStream;
    private readonly SyncStream _panoramaStream;
    private readonly IReadOnlyList<ISyncStream> _allStreams;
    private ISyncRecorder? _panoramaRecorder;
    private long _authorityTick;

    /// <summary>创建六条空同步流。</summary>
    public SyncStreamHub()
    {
        _seatStreams = new SyncStream[GameState.PlayerCount];
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            _seatStreams[seat] = new SyncStream(SyncStreamViewer.ForSeat(seat));
        }

        _spectatorStream = new SyncStream(SyncStreamViewer.Spectator);
        _panoramaStream = new SyncStream(SyncStreamViewer.Panorama);
        _allStreams = Array.AsReadOnly<ISyncStream>(
        [
            _seatStreams[0],
            _seatStreams[1],
            _seatStreams[2],
            _seatStreams[3],
            _spectatorStream,
            _panoramaStream,
        ]);
    }

    /// <summary>全部 6 条同步流（顺序：0–3 座、身份盲观战、255 全景）。</summary>
    public IReadOnlyList<ISyncStream> AllStreams => _allStreams;

    /// <summary>挂接全景流（255）录制器；仅允许挂接一次。</summary>
    /// <param name="recorder">全景同步流录制器。</param>
    /// <exception cref="ArgumentNullException"><paramref name="recorder"/> 为 null。</exception>
    /// <exception cref="InvalidOperationException">已挂接过录制器。</exception>
    public void AttachPanoramaRecorder(ISyncRecorder recorder)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        if (_panoramaRecorder is not null)
        {
            throw new InvalidOperationException("全景流已挂接录制器，禁止重复挂接。");
        }

        _panoramaRecorder = recorder;
    }

    /// <summary>更新当前权威逻辑 tick（供全景录制器按 tick 聚批）。</summary>
    internal void SetAuthorityTick(long authorityTick)
    {
        if (authorityTick > _authorityTick)
        {
            _authorityTick = authorityTick;
        }
    }

    /// <summary>取得指定座位（0–3）的同步流。</summary>
    public ISyncStream ForSeat(byte seat)
    {
        RequireSeat(seat);
        return _seatStreams[seat];
    }

    /// <summary>取得身份盲观战同步流。</summary>
    public ISyncStream ForSpectator() => _spectatorStream;

    /// <summary>取得全景同步流（255）。</summary>
    public ISyncStream ForPanorama() => _panoramaStream;

    /// <summary>按观察座位取流：0–3 返回对应座位流，255 返回全景流。</summary>
    public ISyncStream ForViewer(byte viewerSeat)
    {
        if (viewerSeat < GameState.PlayerCount)
        {
            return _seatStreams[viewerSeat];
        }

        if (viewerSeat == SyncStreamViewer.PanoramaSeat)
        {
            return _panoramaStream;
        }

        throw new ArgumentOutOfRangeException(nameof(viewerSeat), viewerSeat, "观察座位必须是 0–3 或 255。");
    }

    /// <summary>发布公开标量，写入全部 6 条流。</summary>
    public void PublishSyncValue(in SyncValuePayload payload)
    {
        SyncRecord record = SyncRecord.FromSyncValue(payload);
        AppendToAll(record);
    }

    /// <summary>
    /// 发布牌面揭示：当 <paramref name="privateViewerSeat"/> 非空时仅写入该座位流与全景流；
    /// 为 <c>null</c> 时写入全部 6 条流。
    /// </summary>
    public void PublishCardReveal(in CardRevealPayload payload, byte? privateViewerSeat)
    {
        SyncRecord record = SyncRecord.FromCardReveal(payload);
        if (privateViewerSeat is byte targetSeat)
        {
            RequireSeat(targetSeat);
            _seatStreams[targetSeat].Append(record);
            AppendToPanorama(record);
            return;
        }

        AppendToAll(record);
    }

    /// <summary>发布权威裁决答案，写入全部 6 条流。</summary>
    public void PublishActionAnswer(in ActionAnswerPayload payload)
    {
        SyncRecord record = SyncRecord.FromActionAnswer(payload);
        AppendToAll(record);
    }

    /// <summary>发布公开座位状态变化，写入全部 6 条流。</summary>
    public void PublishSeatState(byte seat, SeatState state)
    {
        RequireSeat(seat);
        if (!IsDefinedSeatState(state))
        {
            throw new ArgumentOutOfRangeException(nameof(state), state, "未定义的座位状态。");
        }

        SyncRecord record = SyncRecord.FromSeatControl(SeatControlPayload.ForSeatState(seat, state));
        AppendToAll(record);
    }

    private void AppendToAll(SyncRecord record)
    {
        for (int seat = 0; seat < _seatStreams.Length; seat++)
        {
            _seatStreams[seat].Append(record);
        }

        _spectatorStream.Append(record);
        AppendToPanorama(record);
    }

    private void AppendToPanorama(SyncRecord record)
    {
        SyncRecord appended = _panoramaStream.Append(record);
        _panoramaRecorder?.Write(_authorityTick, in appended);
    }

    private static void RequireSeat(byte seat)
    {
        if (seat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须在 0–3。");
        }
    }

    private static bool IsDefinedSeatState(SeatState state) => state switch
    {
        SeatState.Online or SeatState.Grace or SeatState.Bot or SeatState.Offline => true,
        _ => false,
    };

    private sealed class SyncStream : ISyncStream
    {
        private readonly List<SyncRecord> _records = [];
        private long _lastSeq;

        public SyncStream(SyncStreamViewer viewer)
        {
            Viewer = viewer;
        }

        public SyncStreamViewer Viewer { get; }

        public long LastSeq => _lastSeq;

        public SyncRecord Append(SyncRecord record)
        {
            _lastSeq++;
            SyncRecord sequenced = record.WithSeq(_lastSeq);
            _records.Add(sequenced);
            return sequenced;
        }

        public IReadOnlyList<SyncRecord> Drain(long fromSeqExclusive)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(fromSeqExclusive);
            if (fromSeqExclusive >= _lastSeq)
            {
                return Array.Empty<SyncRecord>();
            }

            return SliceFromIndex((int)fromSeqExclusive);
        }

        public IReadOnlyList<SyncRecord> GetRecordsFrom(long seqInclusive)
        {
            if (_records.Count == 0 || seqInclusive > _lastSeq)
            {
                return Array.Empty<SyncRecord>();
            }

            int startIndex = seqInclusive <= 1 ? 0 : (int)(seqInclusive - 1);
            return SliceFromIndex(startIndex);
        }

        private IReadOnlyList<SyncRecord> SliceFromIndex(int startIndex)
        {
            int count = _records.Count - startIndex;
            SyncRecord[] copy = new SyncRecord[count];
            _records.CopyTo(startIndex, copy, 0, count);
            return Array.AsReadOnly(copy);
        }
    }
}
