using System.Buffers.Binary;
using System.Security.Cryptography;
using Mahjong.Session.Stream;

namespace Mahjong.Session.Replay;

/// <summary>
/// 回放文件写入器：创建时写 Header，逐帧追加 Body，关闭时一次写 Index 与 Trailer。
/// 同 tick 的帧聚成一个 Batch 顶层帧；Body 摘要随写路径增量累计，收尾不回填、不重读文件。
/// 状态从 Open 进入 Completed 或 Failed：非 Open 状态追加帧抛 <see cref="InvalidOperationException"/>，重复收尾是无效操作。
/// </summary>
public sealed class ReplayWriter : IDisposable
{
    /// <summary>Completed 状态的 Trailer flags：bit0 置位，其余位为 0。</summary>
    private const byte CompletedFlag = 1;

    /// <summary>帧长度前缀的字节数。</summary>
    private const int FrameLengthSize = 4;

    private readonly IFileSink _sink;
    private readonly ReplayHeader _header;
    private readonly IncrementalHash _bodyHash;
    private readonly List<RoundState> _rounds = new(ReplayFormat.MaxRounds);
    private List<StreamFrame> _pending = new();
    private long _pendingTick;
    private bool _hasPending;
    private long _bodyBytes;
    private int _frameCount;
    private WriteState _state;
    private bool _disposed;

    private ReplayWriter(IFileSink sink, ReplayHeader header)
    {
        _sink = sink;
        _header = header;
        _bodyHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        _sink.Write(header.Encode());
    }

    /// <summary>写入器状态。</summary>
    private enum WriteState
    {
        /// <summary>Header 已写，Body 可以追加。</summary>
        Open,

        /// <summary>Index 与 Trailer 已写，文件完整。</summary>
        Completed,

        /// <summary>收尾失败或主动放弃，文件不可视为完整。</summary>
        Failed,
    }

    /// <summary>一局的自采样元数据：局首帧序号与 Body 偏移在写帧前取，赢家与净变化由 RoundEnded 回填。</summary>
    private sealed class RoundState
    {
        /// <summary>创建一局的元数据。</summary>
        /// <param name="roundNo">局号 1–8。</param>
        /// <param name="startTick">局首帧序号，即 RoundStarted 所在的顶层帧序号。</param>
        /// <param name="firstFrameOffset">局首帧相对 Body 起点的字节数，指向帧长字段首字节。</param>
        internal RoundState(byte roundNo, long startTick, long firstFrameOffset)
        {
            RoundNo = roundNo;
            StartTick = startTick;
            FirstFrameOffset = firstFrameOffset;
            ScoreDelta = new int[ReplayFormat.SeatCount];
        }

        /// <summary>局号。</summary>
        internal byte RoundNo { get; }

        /// <summary>局首帧序号。</summary>
        internal long StartTick { get; }

        /// <summary>局首帧的 Body 偏移。</summary>
        internal long FirstFrameOffset { get; }

        /// <summary>赢家座位；-1 表示流局或该局尚未结束。</summary>
        internal sbyte WinnerSeat { get; set; } = -1;

        /// <summary>四座本局净变化，未结束时全 0。</summary>
        internal int[] ScoreDelta { get; set; }
    }

    /// <summary>
    /// 一帧对局元数据的解析结果：写盘成功后才应用到 Index 采样，失败批不留下采样项。
    /// </summary>
    private readonly struct RoundUpdate
    {
        /// <summary>创建一条局元数据增量。</summary>
        /// <param name="kind">帧种类，只取 RoundStarted 或 RoundEnded。</param>
        /// <param name="roundNo">局号，仅 RoundStarted 使用。</param>
        /// <param name="winnerSeat">赢家座位，仅 RoundEnded 使用。</param>
        /// <param name="scoreDelta">四座净变化，仅 RoundEnded 使用。</param>
        internal RoundUpdate(StreamEventKind kind, byte roundNo, sbyte winnerSeat, int[] scoreDelta)
        {
            Kind = kind;
            RoundNo = roundNo;
            WinnerSeat = winnerSeat;
            ScoreDelta = scoreDelta;
        }

        /// <summary>帧种类。</summary>
        internal StreamEventKind Kind { get; }

        /// <summary>局号。</summary>
        internal byte RoundNo { get; }

        /// <summary>赢家座位。</summary>
        internal sbyte WinnerSeat { get; }

        /// <summary>四座净变化；RoundStarted 不携带。</summary>
        internal int[] ScoreDelta { get; }
    }

    /// <summary>本写入器使用的字节出口；录制器用它按 Step 刷盘，不经过写入器的收尾逻辑。</summary>
    internal IFileSink Sink => _sink;

    /// <summary>按路径创建写入器：立即以 <see cref="FileMode.CreateNew"/> 打开文件并写出 Header。</summary>
    /// <param name="path">目标文件路径；父目录不存在时创建，同名文件已存在时不覆盖。</param>
    /// <param name="header">回放头；编码后的字节即 Body 起点。</param>
    /// <returns>处于 Open 状态的写入器。</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> 为 null、空或全空白。</exception>
    /// <exception cref="ArgumentNullException"><paramref name="header"/> 为 null。</exception>
    /// <exception cref="IOException">目录无法创建、路径非法或文件已存在。</exception>
    /// <exception cref="UnauthorizedAccessException">没有写权限。</exception>
    public static ReplayWriter Create(string path, ReplayHeader header)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(header);
        return Create(new FileSink(path), header);
    }

    /// <summary>用调用方给的字节出口创建写入器：立即写出 Header，收尾时释放该出口。</summary>
    /// <param name="sink">字节出口；写入器取得所有权，关闭或释放时一并释放。</param>
    /// <param name="header">回放头。</param>
    /// <returns>处于 Open 状态的写入器。</returns>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    /// <exception cref="IOException">写出 Header 失败。</exception>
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

    /// <summary>追加一帧；tick 变化时先把上一批写出。</summary>
    /// <param name="frame">全景流的新帧；种类不得是 Batch 或 HandSync。</param>
    /// <exception cref="ArgumentException">帧种类不可入回放，或帧长、帧内局元数据非法。</exception>
    /// <exception cref="InvalidOperationException">写入器已关闭。</exception>
    /// <exception cref="IOException">写出失败。</exception>
    public void Append(StreamFrame frame)
    {
        ThrowIfNotOpen();
        if (frame.Kind == StreamEventKind.Batch)
        {
            throw new ArgumentException("Batch 只作封包标记，不作为帧追加。", nameof(frame));
        }

        if (frame.Kind == StreamEventKind.HandSync)
        {
            throw new ArgumentException("HandSync 不入回放。", nameof(frame));
        }

        if (_hasPending && frame.Tick != _pendingTick)
        {
            FlushBatch();
        }

        if (!_hasPending)
        {
            _pendingTick = frame.Tick;
            _hasPending = true;
        }

        _pending.Add(frame);
    }

    /// <summary>正常收尾：先写出待封装的帧，用写帧时自采样的局元数据写 Index 与 Trailer。</summary>
    /// <param name="finalStateHash">整场终态哈希，64 个十六进制字符。</param>
    /// <exception cref="ArgumentException">终态哈希格式非法，或自采样局数超过 8。</exception>
    /// <exception cref="IOException">写出或关闭文件失败，此时文件可能截断。</exception>
    public void Close(string finalStateHash)
    {
        if (_state != WriteState.Open)
        {
            return;
        }

        FlushBatchOrFail();
        CloseCore(SnapshotRounds(), finalStateHash);
    }

    /// <summary>正常收尾：先写出待封装的帧，用调用方给的局元数据写 Index 与 Trailer。</summary>
    /// <param name="rounds">局元数据，条数必须等于自采样的 RoundStarted 条数；firstFrameOffset 仍取写帧时的记录。</param>
    /// <param name="finalStateHash">整场终态哈希，64 个十六进制字符。</param>
    /// <exception cref="ArgumentNullException"><paramref name="rounds"/> 为 null。</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="rounds"/> 条数与自采样条数不等、字段越界，或终态哈希格式非法。
    /// </exception>
    /// <exception cref="IOException">写出或关闭文件失败，此时文件可能截断。</exception>
    public void Close(IReadOnlyList<ReplayRound> rounds, string finalStateHash)
    {
        ArgumentNullException.ThrowIfNull(rounds);
        ArgumentNullException.ThrowIfNull(finalStateHash);
        if (_state != WriteState.Open)
        {
            return;
        }

        FlushBatchOrFail();
        CloseCore(rounds, finalStateHash);
    }

    /// <summary>
    /// 失败收尾：先尽力写出待封装的帧，再按实际写出的 Body 字节写 Index 与 Trailer（flags 0）；
    /// 写盘失败被吞掉，状态一律转 Failed。待写批写失败时该批不计入摘要与 Index，收尾仍以已写出的字节为准。
    /// 重复调用是无效操作。
    /// </summary>
    /// <param name="reason">可读的失败原因，只供调用方日志使用。</param>
    /// <exception cref="ArgumentNullException"><paramref name="reason"/> 为 null。</exception>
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

    private void CloseCore(IReadOnlyList<ReplayRound> rounds, string finalStateHash)
    {
        ValidateRounds(rounds);
        if (rounds.Count != _rounds.Count)
        {
            throw new ArgumentException("局元数据条数与自采样的 RoundStarted 条数不等。", nameof(rounds));
        }

        byte[] finalHash = DecodeStateHash(finalStateHash);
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

    /// <summary>
    /// 写出一批：先编码、校验并落盘，写盘成功后才生效摘要、Body 字节数与顶层帧计数，并应用 Index 采样；
    /// 待写批在写盘前已从队列摘除，写失败时该批不留下摘要、计数或 Index 项。
    /// </summary>
    private void FlushBatch()
    {
        if (!_hasPending)
        {
            return;
        }

        List<StreamFrame> frames = _pending;
        _pending = new List<StreamFrame>();
        _hasPending = false;

        byte[] payload = BatchFramer.Encode(frames);
        int length = 1 + payload.Length;
        if (length < ReplayFormat.MinFrameLength || length > ReplayFormat.MaxFrameLength)
        {
            throw new ArgumentException("帧长必须在 2–65535 字节。", nameof(frames));
        }

        int frameIndex = _frameCount;
        long frameOffset = _bodyBytes;
        RoundUpdate?[] updates = new RoundUpdate?[frames.Count];
        int roundCount = _rounds.Count;
        for (int index = 0; index < frames.Count; index++)
        {
            updates[index] = ParseRoundUpdate(frames[index], ref roundCount);
        }

        byte[] buffer = new byte[FrameLengthSize + length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, FrameLengthSize), (uint)length);
        buffer[FrameLengthSize] = (byte)StreamEventKind.Batch;
        payload.CopyTo(buffer.AsSpan(FrameLengthSize + 1));

        _sink.Write(buffer);

        _bodyHash.AppendData(buffer);
        _bodyBytes += buffer.Length;
        _frameCount++;
        for (int index = 0; index < updates.Length; index++)
        {
            if (updates[index] is RoundUpdate update)
            {
                TrackRound(update, frameIndex, frameOffset);
            }
        }
    }

    /// <summary>解析一帧的局元数据并在写盘前完成全部校验；非局边界帧不产生增量。</summary>
    /// <param name="frame">待写出的帧。</param>
    /// <param name="roundCount">已采样的局数；遇到 RoundStarted 时递增，供同批后续帧校验。</param>
    /// <returns>写盘成功后应用的增量；该帧不涉及局元数据时为 null。</returns>
    /// <exception cref="ArgumentException">帧内局元数据非法，此时尚未写出任何字节。</exception>
    private static RoundUpdate? ParseRoundUpdate(StreamFrame frame, ref int roundCount)
    {
        ReadOnlySpan<byte> payload = frame.Payload.Span;
        switch (frame.Kind)
        {
            case StreamEventKind.RoundStarted:
                if (payload.Length < 5)
                {
                    throw new ArgumentException("RoundStarted payload 至少 5 字节。", nameof(frame));
                }

                if (payload[0] == 0 || payload[0] > ReplayFormat.MaxRounds)
                {
                    throw new ArgumentException("局号必须在 1–8。", nameof(frame));
                }

                if (roundCount >= ReplayFormat.MaxRounds)
                {
                    throw new ArgumentException("一局最多 8 条 RoundStarted。", nameof(frame));
                }

                roundCount++;
                return new RoundUpdate(StreamEventKind.RoundStarted, payload[0], -1, Array.Empty<int>());

            case StreamEventKind.RoundEnded:
                if (payload.Length < 19)
                {
                    throw new ArgumentException("RoundEnded payload 至少 19 字节。", nameof(frame));
                }

                if (roundCount == 0)
                {
                    throw new ArgumentException("RoundEnded 之前必须有 RoundStarted。", nameof(frame));
                }

                sbyte winnerSeat = (sbyte)payload[0];
                if (winnerSeat < -1 || winnerSeat >= ReplayFormat.SeatCount)
                {
                    throw new ArgumentException("赢家座位必须是 -1 或 0–3。", nameof(frame));
                }

                int[] scoreDelta = new int[ReplayFormat.SeatCount];
                for (int seat = 0; seat < scoreDelta.Length; seat++)
                {
                    scoreDelta[seat] = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(1 + (seat * 4), 4));
                }

                return new RoundUpdate(StreamEventKind.RoundEnded, 0, winnerSeat, scoreDelta);

            default:
                return null;
        }
    }

    /// <summary>把已写出的帧应用到 Index 采样：RoundStarted 记局首帧，RoundEnded 回填赢家与净变化。</summary>
    /// <param name="update">写盘前解析并校验过的局元数据。</param>
    /// <param name="frameIndex">该帧的顶层帧序号。</param>
    /// <param name="frameOffset">该帧相对 Body 起点的字节数，指向帧长字段首字节。</param>
    private void TrackRound(RoundUpdate update, int frameIndex, long frameOffset)
    {
        if (update.Kind == StreamEventKind.RoundStarted)
        {
            _rounds.Add(new RoundState(update.RoundNo, frameIndex, frameOffset));
            return;
        }

        RoundState current = _rounds[^1];
        current.WinnerSeat = update.WinnerSeat;
        current.ScoreDelta = update.ScoreDelta;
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
