using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Stream;
using Mahjong.Session.Sync;

namespace Mahjong.Tests.Session.Support;

/// <summary>
/// 回放测试支撑：单机 Header、事件 payload 与帧的手工字节、内存字节出口、临时目录与文件段读取。
/// 只造输入与观察字节，不参与断言；期望字节一律在各测试文件内手算，不由生产实现的编码结果生成。
/// </summary>
internal static class ReplayTestData
{
    /// <summary>测试用回放 id（16 位小写十六进制）。</summary>
    internal const string ReplayId = "0123456789abcdef";

    /// <summary>单机 Header 的固定字节数，与 Header 金标（302B）同值。</summary>
    internal const int SinglePlayerHeaderLength = 302;

    /// <summary>测试用会话 seed。</summary>
    internal const long DefaultSeed = 42;

    /// <summary>测试用创建时刻（Unix 毫秒）：2023-11-14T22:13:20Z。</summary>
    internal const long DefaultCreatedAtUnixMs = 1_700_000_000_000;

    /// <summary>测试用 tick 率。</summary>
    internal const byte DefaultTickRate = 10;

    /// <summary>测试用终态哈希（64 个十六进制字符，按 00…1f 递增）。</summary>
    internal const string FinalStateHash = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";

    /// <summary>测试用内容摘要：32 字节固定图案 0x40–0x5f；Header 层只存不比对。</summary>
    internal static byte[] ContentHash()
    {
        byte[] hash = new byte[ReplayFormat.ContentHashSize];
        for (int index = 0; index < hash.Length; index++)
        {
            hash[index] = (byte)(0x40 + index);
        }

        return hash;
    }

    /// <summary>构造单机 Header：四座全 Bot、名字「玩家N」、tokenHash 全 0、三键 settings。</summary>
    internal static ReplayHeader Header(
        long seed = DefaultSeed,
        long createdAtUnixMs = DefaultCreatedAtUnixMs,
        byte tickRate = DefaultTickRate) =>
        new(
            ProtocolVersion.Value,
            RulesVersion.Value,
            ContentHash(),
            tickRate,
            seed,
            createdAtUnixMs,
            ReplayFormat.SeatCount,
            Seats(),
            Settings());

    /// <summary>四座信息：座位号等于下标、32B 全 0 令牌摘要、七字节名、头像 0、全 Bot。</summary>
    internal static ReplaySeatInfo[] Seats()
    {
        ReplaySeatInfo[] seats = new ReplaySeatInfo[ReplayFormat.SeatCount];
        for (byte seat = 0; seat < seats.Length; seat++)
        {
            seats[seat] = new ReplaySeatInfo(
                seat,
                new byte[ReplayFormat.ContentHashSize],
                "玩家" + (seat + 1).ToString(CultureInfo.InvariantCulture),
                0,
                true);
        }

        return seats;
    }

    /// <summary>三键 settings，固定序 rules、turnTimeoutTicks、responseTimeoutTicks。</summary>
    internal static ReplaySettingsEntry[] Settings() =>
    [
        new ReplaySettingsEntry(ReplayFormat.RulesKey, RulesVersion.Value.ToString(CultureInfo.InvariantCulture)),
        new ReplaySettingsEntry(ReplayFormat.TurnTimeoutKey, "600"),
        new ReplaySettingsEntry(ReplayFormat.ResponseTimeoutKey, "150"),
    ];

    /// <summary>造一条流帧。</summary>
    internal static StreamFrame Frame(long seq, long tick, StreamEventKind kind, byte[] payload) =>
        new(seq, tick, kind, payload);

    /// <summary>RoundStarted payload：局号、庄家、发牌后牌墙张数、连庄次数（5B）。</summary>
    internal static byte[] RoundStartedPayload(
        byte roundNo = 1,
        byte bankerSeat = 0,
        ushort wallCount = 84,
        byte dealerStreak = 0)
    {
        byte[] payload = new byte[5];
        payload[0] = roundNo;
        payload[1] = bankerSeat;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2, 2), wallCount);
        payload[4] = dealerStreak;
        return payload;
    }

    /// <summary>RoundEnded payload：赢家座位、四座净变化、计分动作（19B，动作位填 0）。</summary>
    internal static byte[] RoundEndedPayload(sbyte winnerSeat, params int[] scoreDelta)
    {
        if (scoreDelta.Length != ReplayFormat.SeatCount)
        {
            throw new ArgumentException("scoreDelta 必须为四座。", nameof(scoreDelta));
        }

        byte[] payload = new byte[19];
        payload[0] = unchecked((byte)winnerSeat);
        for (int seat = 0; seat < scoreDelta.Length; seat++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(1 + (seat * 4), 4), scoreDelta[seat]);
        }

        return payload;
    }

    /// <summary>GameEnded payload：四座总分、名次 0–3、replayId 长度前缀与 UTF-8 字节（21 + nameLen）。</summary>
    internal static byte[] GameEndedPayload(string replayId, params int[] totalScores)
    {
        if (totalScores.Length != ReplayFormat.SeatCount)
        {
            throw new ArgumentException("totalScores 必须为四座。", nameof(totalScores));
        }

        byte[] replayBytes = Encoding.UTF8.GetBytes(replayId);
        byte[] payload = new byte[21 + replayBytes.Length];
        for (int seat = 0; seat < totalScores.Length; seat++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(seat * 4, 4), totalScores[seat]);
        }

        for (int index = 0; index < ReplayFormat.SeatCount; index++)
        {
            payload[16 + index] = (byte)index;
        }

        payload[20] = (byte)replayBytes.Length;
        replayBytes.CopyTo(payload, 21);
        return payload;
    }

    /// <summary>Deal payload：座位、张数与物理牌 id（2 + 2 × count）。</summary>
    internal static byte[] DealPayload(byte seat, params ushort[] tileIds)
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

    /// <summary>TurnStarted payload：座位与截止 tick（9B）。</summary>
    internal static byte[] TurnStartedPayload(byte seat, long deadlineTick)
    {
        byte[] payload = new byte[9];
        payload[0] = seat;
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(1, 8), deadlineTick);
        return payload;
    }

    /// <summary>Drew payload：座位、物理牌 id、摸后牌墙张数（7B）。</summary>
    internal static byte[] DrewPayload(byte seat, int tileId, ushort wallCount)
    {
        byte[] payload = new byte[7];
        payload[0] = seat;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(1, 4), tileId);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(5, 2), wallCount);
        return payload;
    }

    /// <summary>Discarded payload：座位、弃牌槽位、物理牌 id（5B）。</summary>
    internal static byte[] DiscardedPayload(byte seat, ushort slot, ushort tileId)
    {
        byte[] payload = new byte[5];
        payload[0] = seat;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(1, 2), slot);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(3, 2), tileId);
        return payload;
    }

    /// <summary>Meld payload：座位、副露种类、张数、牌 id 与目标座位（4 + 2 × count）。</summary>
    internal static byte[] MeldPayload(byte seat, byte meldKind, byte targetSeat, params ushort[] tileIds)
    {
        byte[] payload = new byte[4 + (tileIds.Length * 2)];
        payload[0] = seat;
        payload[1] = meldKind;
        payload[2] = (byte)tileIds.Length;
        for (int index = 0; index < tileIds.Length; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(3 + (index * 2), 2), tileIds[index]);
        }

        payload[3 + (tileIds.Length * 2)] = targetSeat;
        return payload;
    }

    /// <summary>RequestOpened payload：请求 id、座位、种类、允许动作位与截止 tick（20B）。</summary>
    internal static byte[] RequestOpenedPayload(long requestId, byte seat, byte kind, ushort allowed, long deadlineTick)
    {
        byte[] payload = new byte[20];
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(0, 8), requestId);
        payload[8] = seat;
        payload[9] = kind;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(10, 2), allowed);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(12, 8), deadlineTick);
        return payload;
    }

    /// <summary>RequestClosed payload（应答在位）：请求 id、结果、应答长度 5、动作、槽位与牌 id（16B）。</summary>
    internal static byte[] RequestClosedAnsweredPayload(long requestId, byte outcome, byte verb, ushort slot, ushort cardId)
    {
        byte[] payload = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(0, 8), requestId);
        payload[8] = outcome;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(9, 2), 5);
        payload[11] = verb;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(12, 2), slot);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(14, 2), cardId);
        return payload;
    }

    /// <summary>SeatStateChanged payload：座位与状态编码（2B）。</summary>
    internal static byte[] SeatStateChangedPayload(byte seat, byte state) => [seat, state];

    /// <summary>HorseRevealed payload：马牌座位与物理牌 id（3B）。</summary>
    internal static byte[] HorseRevealedPayload(byte seat, ushort tileId)
    {
        byte[] payload = new byte[3];
        payload[0] = seat;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(1, 2), tileId);
        return payload;
    }

    /// <summary>造一条全景同步记录：首局庄家标量。</summary>
    internal static SyncRecord SyncBanker(long seq, byte bankerSeat, long authorityTick) =>
        SyncRecord.FromSyncValue(new SyncValuePayload(SyncTag.Banker, bankerSeat, authorityTick), seq);

    /// <summary>造一条全景同步记录：牌面揭示。</summary>
    internal static SyncRecord SyncReveal(
        long seq,
        ZoneKind zone,
        byte seat,
        ushort slot,
        ushort tileId,
        RevealReason reason) =>
        SyncRecord.FromCardReveal(new CardRevealPayload(zone, seat, slot, tileId, reason), seq);

    /// <summary>造一条全景同步记录：权威决策裁决。</summary>
    internal static SyncRecord SyncAnswer(
        long seq,
        long decisionId,
        byte seat,
        CommandVerb verb,
        ushort slot,
        long authorityTick) =>
        SyncRecord.FromActionAnswer(new ActionAnswerPayload(decisionId, seat, verb, slot, authorityTick), seq);

    /// <summary>造一条全景同步记录：座位托管状态。</summary>
    internal static SyncRecord SyncSeatState(long seq, byte seat, SeatState state) =>
        SyncRecord.FromSeatControl(SeatControlPayload.ForSeatState(seat, state), seq);

    /// <summary>造一条 RoundResult 供测试回填 Index。</summary>
    internal static RoundResult MakeRoundResult(byte roundNo, sbyte winnerSeat, params int[] scoreDelta)
    {
        short[] deltas = new short[ReplayFormat.SeatCount];
        for (int i = 0; i < deltas.Length; i++)
        {
            deltas[i] = checked((short)scoreDelta[i]);
        }

        byte winner = winnerSeat < 0 ? RoundResult.NoWinnerSeat : (byte)winnerSeat;
        return new RoundResult(roundNo, 0, winner, ScoreActionType.None, deltas, new short[ReplayFormat.SeatCount]);
    }

    /// <summary>用内存出口写一份结构合法的一局 v2 回放并返回全部字节：4 个顶层帧、1 局、7 条同步记录、正常收尾。</summary>
    internal static byte[] ValidReplayBytes(ReplayHeader? header = null)
    {
        MemoryFileSink sink = new();
        using ReplayWriter writer = ReplayWriter.Create(sink, header ?? Header());
        long seq = 1;
        writer.Append(0, SyncSeatState(seq++, 0, SeatState.Online));
        writer.MarkRoundStarted(1, 1);
        writer.Append(1, SyncBanker(seq++, 0, 1));
        writer.Append(1, SyncReveal(seq++, ZoneKind.Hand, 0, 0, 21, RevealReason.Deal));
        writer.Append(2, SyncReveal(seq++, ZoneKind.Hand, 0, 13, 22, RevealReason.Draw));
        writer.Append(2, SyncAnswer(seq++, 1, 0, CommandVerb.Discard, 0, 2));
        writer.Append(2, SyncReveal(seq++, ZoneKind.Hand, 0, 0, 21, RevealReason.Discard));
        writer.MarkRoundEnded(MakeRoundResult(1, 2, 10, -5, -3, -2));
        writer.Append(3, SyncSeatState(seq, 0, SeatState.Offline));
        writer.Close(FinalStateHash);
        return sink.ToArray();
    }

    /// <summary>按给定 Header、Body 字节与顶层帧数拼一份文件：Index 为 0 局、Trailer 的段摘要按入参 Body 计算。</summary>
    internal static byte[] ReplayBytes(ReplayHeader header, byte[] body, int frameCount)
    {
        byte[] headerBytes = header.Encode();
        int indexLength = ReplayFormat.IndexFixedSize;
        byte[] index = new byte[indexLength];
        long indexOffset = headerBytes.Length + body.Length;
        byte[] file = new byte[indexOffset + indexLength + ReplayFormat.TrailerSize];
        headerBytes.CopyTo(file, 0);
        body.CopyTo(file, headerBytes.Length);
        index.CopyTo(file, (int)indexOffset);

        Span<byte> trailer = file.AsSpan((int)(indexOffset + indexLength));
        BinaryPrimitives.WriteUInt64LittleEndian(trailer[..8], (ulong)indexOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(trailer.Slice(8, 4), (uint)indexLength);
        BinaryPrimitives.WriteUInt32LittleEndian(trailer.Slice(12, 4), (uint)frameCount);
        trailer[48] = 1;
        SHA256.HashData(body).CopyTo(trailer.Slice(49, ReplayFormat.ContentHashSize));
        return file;
    }

    /// <summary>拼一个顶层帧：u32 长度字段 + 类型字节 + payload。</summary>
    internal static byte[] FrameBytes(byte type, byte[] payload)
    {
        byte[] frame = new byte[4 + 1 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), (uint)(1 + payload.Length));
        frame[4] = type;
        payload.CopyTo(frame, 5);
        return frame;
    }

    /// <summary>拼一个 Batch payload：frameCount u16 + (type + payload)[]；<paramref name="declaredCount"/> 可与实际子帧数不同。</summary>
    internal static byte[] BatchPayload(ushort declaredCount, params (byte Type, byte[] Payload)[] subFrames)
    {
        int size = BatchHeaderSize;
        foreach ((byte _, byte[] payload) in subFrames)
        {
            size += 1 + payload.Length;
        }

        byte[] buffer = new byte[size];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, BatchHeaderSize), declaredCount);
        int offset = BatchHeaderSize;
        foreach ((byte type, byte[] payload) in subFrames)
        {
            buffer[offset++] = type;
            payload.CopyTo(buffer, offset);
            offset += payload.Length;
        }

        return buffer;
    }

    /// <summary>Batch 封包头字节数（frameCount u16）。</summary>
    internal const int BatchHeaderSize = 2;

    /// <summary>逐帧走一遍 Body，返回每个顶层帧的帧长字段相对 Body 起点的偏移。</summary>
    internal static long[] BodyFrameOffsets(byte[] file, int bodyStart, int indexOffset)
    {
        List<long> offsets = [];
        int position = bodyStart;
        while (position < indexOffset)
        {
            offsets.Add(position - bodyStart);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(position, 4));
            position += 4 + (int)length;
        }

        if (position != indexOffset)
        {
            throw new InvalidOperationException("Body 帧长与 Index 起点不自洽，测试构造有误。");
        }

        return offsets.ToArray();
    }

    /// <summary>读 Trailer 的 indexOffset / indexLength / frameCount / flags，供断言算式。</summary>
    internal static (long IndexOffset, int IndexLength, int FrameCount, byte Flags) ReadTrailer(byte[] file)
    {
        int trailerOffset = file.Length - ReplayFormat.TrailerSize;
        return (
            (long)BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(trailerOffset, 8)),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(trailerOffset + 8, 4)),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(trailerOffset + 12, 4)),
            file[trailerOffset + 48]);
    }

    /// <summary>读 Index 的一局：局号、局首帧序号、局首帧偏移、赢家座位与四座净变化。</summary>
    internal static (byte RoundNo, long StartTick, ulong FirstFrameOffset, sbyte WinnerSeat, int[] ScoreDelta) ReadIndexEntry(
        byte[] file,
        int indexOffset,
        int roundIndex)
    {
        int entryOffset = indexOffset + 1 + (roundIndex * ReplayFormat.IndexEntrySize);
        int[] scoreDelta = new int[ReplayFormat.SeatCount];
        for (int seat = 0; seat < scoreDelta.Length; seat++)
        {
            scoreDelta[seat] = BinaryPrimitives.ReadInt32LittleEndian(
                file.AsSpan(entryOffset + 18 + (seat * 4), 4));
        }

        return (
            file[entryOffset],
            BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(entryOffset + 1, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(entryOffset + 9, 8)),
            unchecked((sbyte)file[entryOffset + 17]),
            scoreDelta);
    }
}

/// <summary>内存字节出口：写侧测试用它取得完整文件字节，不落盘；释放是无效操作。</summary>
internal sealed class MemoryFileSink : IFileSink
{
    private readonly MemoryStream _stream = new();

    /// <inheritdoc />
    public void Write(ReadOnlySpan<byte> data) => _stream.Write(data);

    /// <inheritdoc />
    public void Flush()
    {
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }

    /// <summary>已写字节的副本。</summary>
    internal byte[] ToArray() => _stream.ToArray();
}

/// <summary>测试临时目录：建在系统临时目录下，释放时递归删除，删除失败不抛出。</summary>
internal sealed class ReplayTempDirectory : IDisposable
{
    /// <summary>创建并返回一个空临时目录。</summary>
    internal ReplayTempDirectory()
    {
        Root = Path.Combine(Path.GetTempPath(), "mahjong-replay-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    /// <summary>临时目录绝对路径。</summary>
    internal string Root { get; }

    /// <summary>目录内的文件绝对路径。</summary>
    internal string PathOf(string name) => Path.Combine(Root, name);

    /// <summary>写入一个文件并返回其绝对路径。</summary>
    internal string Write(string name, byte[] bytes)
    {
        string path = PathOf(name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>清理尝试次数上限；每次失败后先等终结器释放句柄再重试。</summary>
    private const int CleanupAttempts = 3;

    /// <summary>
    /// 递归删除临时目录：有界重试（最多 <see cref="CleanupAttempts"/> 次，失败间隔先跑终结器并短暂自旋），
    /// 仍失败则保留残留。清理是 best-effort，不抛出、不决定用例结果。
    /// </summary>
    public void Dispose()
    {
        for (int attempt = 1; attempt <= CleanupAttempts; attempt++)
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < CleanupAttempts)
            {
                PauseBeforeCleanupRetry();
            }
            catch (UnauthorizedAccessException) when (attempt < CleanupAttempts)
            {
                PauseBeforeCleanupRetry();
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    /// <summary>重试前的短间隔：等待尚未释放的文件句柄被终结器回收。</summary>
    private static void PauseBeforeCleanupRetry()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        SpinWait.SpinUntil(static () => false, 25);
    }
}
