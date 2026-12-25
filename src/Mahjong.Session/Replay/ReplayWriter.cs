using System.Buffers.Binary;
using Mahjong.Core.Crypto;
using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Session.Replay;

/// <summary>
/// 回放 v2 文件写入器：创建时写 Header，按权威逻辑 tick 聚批写出全景同步流（255）的 <see cref="SyncRecord"/>，
/// 关闭时一次写 Index 与 Trailer（含 <c>StateHash.ComputePublicView(state, 255)</c> 与 Body SHA-256）。
/// 状态从 Open 进入 Completed 或 Failed：非 Open 状态追加记录抛 <see cref="InvalidOperationException"/>，重复收尾无副作用。
/// </summary>
public sealed class ReplayWriter : IDisposable
{
    /// <summary>Completed 状态的 Trailer flags：bit0 置位，其余位为 0。</summary>
    private const byte CompletedFlag = 1;

    /// <summary>帧长度前缀的字节数。</summary>
    private const int FrameLengthSize = 4;

    private readonly IFileSink _sink;
    private readonly ReplayHeader _header;
    private readonly ManagedSha256 _bodyHash;
    private readonly List<RoundState> _rounds = new(ReplayFormat.MaxRounds);
    private List<SyncRecord> _pending = [];
    private long _pendingTick;
    private bool _hasPending;
    private byte? _pendingRoundStart;
    private long _lastSeq;
    private long _bodyBytes;
    private int _frameCount;
    private WriteState _state;
    private bool _disposed;

    private ReplayWriter(IFileSink sink, ReplayHeader header)
    {
        _sink = sink;
        _header = header;
        _bodyHash = new ManagedSha256();
        _sink.Write(header.Encode());
    }

    private enum WriteState
    {
        Open,
        Completed,
        Failed,
    }

    private sealed class RoundState
    {
        internal RoundState(byte roundNo, long startTick, long firstFrameOffset)
        {
            RoundNo = roundNo;
            StartTick = startTick;
            FirstFrameOffset = firstFrameOffset;
            ScoreDelta = new int[ReplayFormat.SeatCount];
        }

        internal byte RoundNo { get; }

        internal long StartTick { get; }

        internal long FirstFrameOffset { get; }

        internal sbyte WinnerSeat { get; set; } = -1;

        internal int[] ScoreDelta { get; set; }
    }

    /// <summary>本写入器使用的字节出口；录制器用它按 Step 刷盘，不改变批边界。</summary>
    internal IFileSink Sink => _sink;

    /// <summary>按路径创建写入器：立即以 <see cref="FileMode.CreateNew"/> 打开文件并写出 Header。</summary>
    public static ReplayWriter Create(string path, ReplayHeader header)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(header);
        return Create(new FileSink(path), header);
    }

    /// <summary>用调用方给的字节出口创建写入器：立即写出 Header，收尾时释放该出口。</summary>
    public static ReplayWriter Create(IFileSink sink, ReplayHeader header)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(header);

        try
        {
            return new ReplayWriter(sink, header);
        }
        catch
        {
            DisposeQuietly(sink);
            throw;
        }
    }

    /// <summary>
    /// 追加一条全景流同步记录；tick 变化时先把上一批写出。
    /// 拒绝 <see cref="SeatControlKind.UiAttachMode"/>、牌墙揭示（<see cref="ZoneKind.Wall"/>）与非连续序号。
    /// </summary>
    public void Append(long authorityTick, in SyncRecord record)
    {
        ThrowIfNotOpen();
        if (authorityTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(authorityTick), authorityTick, "权威 tick 不能为负。");
        }

        ValidateRecord(in record);

        if (_hasPending && authorityTick != _pendingTick)
        {
            FlushBatch();
        }

        if (!_hasPending)
        {
            _pendingTick = authorityTick;
            _hasPending = true;
        }

        _pending.Add(record);
        _lastSeq = record.Seq;
    }

    /// <summary>标记一局开始，用于自采样 Index 的局首帧号与偏移。</summary>
    public void MarkRoundStarted(byte roundNo, long authorityTick)
    {
        ThrowIfNotOpen();
        if (roundNo == 0 || roundNo > ReplayFormat.MaxRounds)
        {
            throw new ArgumentOutOfRangeException(nameof(roundNo), roundNo, $"局号必须在 1–{ReplayFormat.MaxRounds}。");
        }

        if (_rounds.Count + (_pendingRoundStart.HasValue ? 1 : 0) >= ReplayFormat.MaxRounds)
        {
            throw new ArgumentException($"一场最多 {ReplayFormat.MaxRounds} 局。", nameof(roundNo));
        }

        if (_hasPending && _pendingTick != authorityTick)
        {
            FlushBatch();
        }

        _pendingRoundStart = roundNo;
    }

    /// <summary>标记当前局结束：先落盘当前批以切分局边界，再回填赢家与四座净变化。</summary>
    public void MarkRoundEnded(RoundResult result)
    {
        ThrowIfNotOpen();
        FlushBatch();
        if (_rounds.Count == 0)
        {
            throw new InvalidOperationException("MarkRoundEnded 之前必须有 MarkRoundStarted。");
        }

        sbyte winnerSeat = result.WinnerSeat == RoundResult.NoWinnerSeat
            ? (sbyte)-1
            : checked((sbyte)result.WinnerSeat);
        if (winnerSeat < -1 || winnerSeat >= ReplayFormat.SeatCount)
        {
            throw new ArgumentOutOfRangeException(nameof(result), winnerSeat, "赢家座位必须是 -1 或 0–3。");
        }

        int[] delta = new int[ReplayFormat.SeatCount];
        for (int seat = 0; seat < delta.Length; seat++)
        {
            delta[seat] = result.ScoreDelta[seat];
        }

        RoundState current = _rounds[^1];
        current.WinnerSeat = winnerSeat;
        current.ScoreDelta = delta;
    }

    /// <summary>正常收尾：先写出待封装的批，用自采样的局元数据写 Index 与 Trailer。</summary>
    /// <param name="finalPublicStateHash">全景终态哈希，64 个十六进制字符。</param>
    public void Close(string finalPublicStateHash)
    {
        if (_state != WriteState.Open)
        {
            return;
        }

        FlushBatchOrFail();
        CloseCore(SnapshotRounds(), finalPublicStateHash);
    }

    /// <summary>正常收尾：先写出待封装的批，用调用方给的局元数据写 Index 与 Trailer。</summary>
    public void Close(IReadOnlyList<ReplayRound> rounds, string finalPublicStateHash)
    {
        ArgumentNullException.ThrowIfNull(rounds);
        ArgumentNullException.ThrowIfNull(finalPublicStateHash);
        if (_state != WriteState.Open)
        {
            return;
        }

        FlushBatchOrFail();
        CloseCore(rounds, finalPublicStateHash);
    }

    /// <summary>失败收尾：尽力写出待封装的批，再按实际写出的 Body 字节写 Index 与 Trailer（flags 0）。</summary>
    public void Abort(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (_state != WriteState.Open)
        {
            return;
        }

        try
        {
            try
            {
                FlushBatch();
            }
            catch (IOException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            byte[] index = EncodeIndex(SnapshotRounds());
            long indexOffset = _header.EncodedLength + _bodyBytes;
            byte[] bodyHash = _bodyHash.GetHashAndReset();
            _sink.Write(index);
            WriteTrailer(indexOffset, index.Length, flags: 0, new byte[ReplayFormat.ContentHashSize], bodyHash);
            _sink.Flush();
        }
        catch (IOException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            _state = WriteState.Failed;
            DisposeQuietly(_sink);
            _bodyHash.Dispose();
        }
    }

    /// <summary>释放写入器：仍处于 Open 时按失败收尾，随后释放摘要与字节出口。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_state == WriteState.Open)
        {
            Abort("写入器释放前未关闭。");
        }

        _bodyHash.Dispose();
    }

    private void ValidateRecord(in SyncRecord record)
    {
        if (record.Kind is < SyncKind.SyncValue or > SyncKind.SeatControl)
        {
            throw new ArgumentOutOfRangeException(nameof(record), record.Kind, "未定义的同步原语种类。");
        }

        long expectedSeq = _lastSeq + 1;
        if (record.Seq != expectedSeq)
        {
            throw new ArgumentException($"全景同步流序号必须严格连续：期望 {expectedSeq}，实际 {record.Seq}。", nameof(record));
        }

        if (record.Kind == SyncKind.CardReveal && record.CardReveal.Zone == ZoneKind.Wall)
        {
            throw new ArgumentException("回放禁止写入未摸牌墙（ZoneKind.Wall）揭示。", nameof(record));
        }

        if (record.Kind == SyncKind.SeatControl && record.SeatControl.ControlKind == SeatControlKind.UiAttachMode)
        {
            throw new ArgumentException("UiDetached/UiAttached 控制帧不得写入回放 Body。", nameof(record));
        }
    }

    private void CloseCore(IReadOnlyList<ReplayRound> rounds, string finalPublicStateHash)
    {
        ValidateRounds(rounds);
        if (rounds.Count != _rounds.Count)
        {
            throw new ArgumentException("局元数据条数与自采样的局数不等。", nameof(rounds));
        }

        byte[] finalHash = DecodeStateHash(finalPublicStateHash);
        byte[] index = EncodeIndex(rounds);
        long indexOffset = _header.EncodedLength + _bodyBytes;
        byte[] bodyHash = _bodyHash.GetHashAndReset();
        _bodyHash.Dispose();

        try
        {
            _sink.Write(index);
            WriteTrailer(indexOffset, index.Length, CompletedFlag, finalHash, bodyHash);
            _sink.Flush();
            _sink.Dispose();
        }
        catch
        {
            _state = WriteState.Failed;
            DisposeQuietly(_sink);
            throw;
        }

        _state = WriteState.Completed;
    }

    private void FlushBatchOrFail()
    {
        try
        {
            FlushBatch();
        }
        catch
        {
            _state = WriteState.Failed;
            DisposeQuietly(_sink);
            _bodyHash.Dispose();
            throw;
        }
    }

    private void FlushBatch()
    {
        if (!_hasPending)
        {
            return;
        }

        List<SyncRecord> records = _pending;
        long tick = _pendingTick;
        byte? roundStart = _pendingRoundStart;
        _pending = [];
        _hasPending = false;
        _pendingRoundStart = null;

        byte[] payload = ReplaySyncCodec.EncodeBatch(tick, records);
        int length = 1 + payload.Length;
        if (length < ReplayFormat.MinFrameLength || length > ReplayFormat.MaxFrameLength)
        {
            throw new ArgumentException("帧长必须在 2–65535 字节。", nameof(records));
        }

        int frameIndex = _frameCount;
        long frameOffset = _bodyBytes;

        byte[] buffer = new byte[FrameLengthSize + length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, FrameLengthSize), (uint)length);
        buffer[FrameLengthSize] = ReplayFormat.SyncBatchFrameType;
        payload.CopyTo(buffer.AsSpan(FrameLengthSize + 1));

        _sink.Write(buffer);

        _bodyHash.AppendData(buffer);
        _bodyBytes += buffer.Length;
        _frameCount++;
        if (roundStart is byte roundNo)
        {
            _rounds.Add(new RoundState(roundNo, frameIndex, frameOffset));
        }
    }

    private IReadOnlyList<ReplayRound> SnapshotRounds()
    {
        ReplayRound[] snapshot = new ReplayRound[_rounds.Count];
        for (int index = 0; index < _rounds.Count; index++)
        {
            RoundState round = _rounds[index];
            snapshot[index] = new ReplayRound(
                round.RoundNo,
                round.StartTick,
                round.WinnerSeat,
                (int[])round.ScoreDelta.Clone());
        }

        return snapshot;
    }

    private static void ValidateRounds(IReadOnlyList<ReplayRound> rounds)
    {
        if (rounds.Count > ReplayFormat.MaxRounds)
        {
            throw new ArgumentException("局数不得超过 8。", nameof(rounds));
        }

        foreach (ReplayRound round in rounds)
        {
            if (round.RoundNo == 0 || round.RoundNo > ReplayFormat.MaxRounds)
            {
                throw new ArgumentException("局号必须在 1–8。", nameof(rounds));
            }

            if (round.StartTick < 0)
            {
                throw new ArgumentException("startTick 不能为负。", nameof(rounds));
            }

            if (round.WinnerSeat < -1 || round.WinnerSeat >= ReplayFormat.SeatCount)
            {
                throw new ArgumentException("赢家座位必须是 -1 或 0–3。", nameof(rounds));
            }

            if (round.ScoreDelta is null || round.ScoreDelta.Length != ReplayFormat.SeatCount)
            {
                throw new ArgumentException("scoreDelta 必须是四座。", nameof(rounds));
            }
        }
    }

    private byte[] EncodeIndex(IReadOnlyList<ReplayRound> rounds)
    {
        ReplayBinaryWriter writer = new(ReplayFormat.IndexFixedSize + (rounds.Count * ReplayFormat.IndexEntrySize));
        writer.WriteByte((byte)rounds.Count);
        for (int index = 0; index < rounds.Count; index++)
        {
            ReplayRound round = rounds[index];
            writer.WriteByte(round.RoundNo);
            writer.WriteInt64(round.StartTick);
            writer.WriteUInt64((ulong)_rounds[index].FirstFrameOffset);
            writer.WriteSByte(round.WinnerSeat);
            for (int seat = 0; seat < round.ScoreDelta.Length; seat++)
            {
                writer.WriteInt32(round.ScoreDelta[seat]);
            }
        }

        writer.WriteUInt16(0);
        return writer.ToArray();
    }

    private void WriteTrailer(long indexOffset, int indexLength, byte flags, byte[] finalStateHash, byte[] bodyHash)
    {
        ReplayBinaryWriter writer = new(ReplayFormat.TrailerSize);
        writer.WriteUInt64((ulong)indexOffset);
        writer.WriteUInt32((uint)indexLength);
        writer.WriteUInt32((uint)_frameCount);
        writer.WriteBytes(finalStateHash);
        writer.WriteByte(flags);
        writer.WriteBytes(bodyHash);
        _sink.Write(writer.WrittenSpan);
    }

    private static byte[] DecodeStateHash(string finalStateHash)
    {
        if (finalStateHash is null || finalStateHash.Length != 64)
        {
            throw new ArgumentException("终态哈希必须是 64 个十六进制字符。", nameof(finalStateHash));
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(finalStateHash);
        }
        catch (FormatException)
        {
            throw new ArgumentException("终态哈希必须是 64 个十六进制字符。", nameof(finalStateHash));
        }

        if (bytes.Length != ReplayFormat.ContentHashSize)
        {
            throw new ArgumentException("终态哈希必须是 32 字节。", nameof(finalStateHash));
        }

        return bytes;
    }

    private void ThrowIfNotOpen()
    {
        if (_state != WriteState.Open)
        {
            throw new InvalidOperationException("写入器已关闭，不能再追加帧。");
        }
    }

    private static void DisposeQuietly(IFileSink sink)
    {
        try
        {
            sink.Dispose();
        }
        catch (IOException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }
}
