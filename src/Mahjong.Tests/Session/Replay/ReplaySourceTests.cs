using System.Buffers.Binary;
using System.Globalization;
using Mahjong.Core.Content;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Support;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// <see cref="ReplaySource"/> 的公开面与拒播分类：顶层帧数取自 Trailer、局首帧取自 Index、
/// 拖动取帧按可播放末帧夹取、五类拒播各自命中且不改写原文件。
/// 造件只用测试支撑与写侧，期望值一律手算（帧号由 tick 分组规则推出），不由被测实现生成。
/// </summary>
public sealed class ReplaySourceTests
{
    /// <summary>仓库 content/ 的真实内容目录；内容摘要比对取它的 contentHash。</summary>
    private static readonly Lazy<ContentCatalog> RealContent =
        new(static () => ContentCatalog.Load(RepoPaths.ContentDirectory));

    [Fact]
    public void Open_ExposesTrailerTruthAndExpandedFrames()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteCompletedReplay(temp);
        (_, _, int trailerFrameCount, byte trailerFlags) = ReplayTestData.ReadTrailer(File.ReadAllBytes(path));

        using ReplaySource source = ReplaySource.Open(path, RealContent.Value);

        Assert.Equal(6, trailerFrameCount);
        Assert.Equal(1, trailerFlags);
        Assert.Equal(6, source.FrameCount);
        Assert.Equal(9, source.Frames.Count);
        Assert.Equal(10, source.TickRate);
        Assert.Equal(10, source.Header.TickRate);
        Assert.Equal(42, source.Header.Seed);
        Assert.True(source.IsCompleted);
        Assert.Equal(5, source.LastPlayableFrame);
        Assert.Equal(2, source.Rounds.Count);
    }

    [Fact]
    public void Frames_PreserveFileOrderAndShareTopLevelIndexOfTheirBatch()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteCompletedReplay(temp);

        using ReplaySource source = ReplaySource.Open(path, RealContent.Value);

        (int FrameIndex, SyncKind Kind)[] expected =
        [
            (0, SyncKind.SeatControl),
            (0, SyncKind.SyncValue),
            (1, SyncKind.CardReveal),
            (1, SyncKind.CardReveal),
            (1, SyncKind.ActionAnswer),
            (2, SyncKind.CardReveal),
            (3, SyncKind.CardReveal),
            (4, SyncKind.CardReveal),
            (5, SyncKind.SeatControl),
        ];

        Assert.Equal(expected.Length, source.Frames.Count);
        for (int index = 0; index < expected.Length; index++)
        {
            Assert.Equal(expected[index].FrameIndex, source.Frames[index].FrameIndex);
            Assert.Equal(expected[index].Kind, source.Frames[index].Record.Kind);
        }

        Assert.Equal((ushort)22, source.Frames[3].Record.CardReveal.TileId);
    }

    [Fact]
    public void RoundStartFrame_ReturnsIndexStartTick()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteCompletedReplay(temp);

        using ReplaySource source = ReplaySource.Open(path, RealContent.Value);

        Assert.Equal(0, source.RoundStartFrame(0));
        Assert.Equal(3, source.RoundStartFrame(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.RoundStartFrame(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.RoundStartFrame(-1));
    }

    [Fact]
    public void GetFramesAt_ReturnsEverySubFrameOfThatIndex()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteCompletedReplay(temp);

        using ReplaySource source = ReplaySource.Open(path, RealContent.Value);

        IReadOnlyList<ReplayFrame> first = source.GetFramesAt(0);
        Assert.Equal(2, first.Count);
        Assert.All(first, frame => Assert.Equal(0, frame.FrameIndex));

        IReadOnlyList<ReplayFrame> second = source.GetFramesAt(1);
        Assert.Equal(3, second.Count);
        Assert.All(second, frame => Assert.Equal(1, frame.FrameIndex));

        Assert.Single(source.GetFramesAt(5));
        Assert.Empty(source.GetFramesAt(6));
        Assert.Empty(source.GetFramesAt(-1));
        Assert.Empty(source.GetFramesAt(int.MinValue));
    }

    [Fact]
    public void GetFramesFrom_StartsAtGivenTopLevelIndex()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteCompletedReplay(temp);

        using ReplaySource source = ReplaySource.Open(path, RealContent.Value);

        Assert.Equal(9, source.GetFramesFrom(0).Count);
        Assert.Equal(4, source.GetFramesFrom(2).Count);
        Assert.Equal(3, source.GetFramesFrom(3).Count);
        Assert.Empty(source.GetFramesFrom(6));

        // 负值按 0 处理（与 SeekToFrame 一致）：从文件头起共 9 个展开帧。
        IReadOnlyList<ReplayFrame> fromNegative = source.GetFramesFrom(-5);
        Assert.Equal(9, fromNegative.Count);
        Assert.Equal(0, fromNegative[0].FrameIndex);
        Assert.Equal(5, fromNegative[^1].FrameIndex);
    }

    [Fact]
    public void SeekToFrame_ClipsToPlayableRangeAndEndsOnTargetIndex()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteCompletedReplay(temp);

        using ReplaySource source = ReplaySource.Open(path, RealContent.Value);

        IReadOnlyList<ReplayFrame> start = source.SeekToFrame(0);
        Assert.Equal(2, start.Count);
        Assert.Equal(0, start[^1].FrameIndex);

        IReadOnlyList<ReplayFrame> middle = source.SeekToFrame(1);
        Assert.Equal(5, middle.Count);
        Assert.Equal(1, middle[^1].FrameIndex);

        IReadOnlyList<ReplayFrame> second = source.SeekToFrame(2);
        Assert.Equal(6, second.Count);
        Assert.Equal(2, second[^1].FrameIndex);

        IReadOnlyList<ReplayFrame> beyond = source.SeekToFrame(999);
        Assert.Equal(9, beyond.Count);
        Assert.Equal(5, beyond[^1].FrameIndex);

        IReadOnlyList<ReplayFrame> negative = source.SeekToFrame(-3);
        Assert.Equal(2, negative.Count);
        Assert.Equal(0, negative[^1].FrameIndex);
    }

    [Fact]
    public void LastPlayableFrame_StopsAtLastRoundEndedWhenTrailerIsNotCompleted()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteAbortedReplayWithRoundEnded(temp);

        using ReplaySource source = ReplaySource.Open(path, RealContent.Value);

        Assert.False(source.IsCompleted);
        Assert.Equal(3, source.FrameCount);
        Assert.Equal(1, source.LastPlayableFrame);

        IReadOnlyList<ReplayFrame> frames = source.SeekToFrame(2);
        Assert.Equal(2, frames.Count);
        Assert.Equal(1, frames[^1].FrameIndex);
    }

    [Fact]
    public void LastPlayableFrame_IsZeroWhenAbortedBeforeAnyRoundEnded()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteAbortedReplayWithoutRoundEnded(temp);

        using ReplaySource source = ReplaySource.Open(path, RealContent.Value);

        Assert.False(source.IsCompleted);
        Assert.Equal(2, source.FrameCount);
        Assert.Equal(0, source.LastPlayableFrame);
        Assert.Single(source.SeekToFrame(1));
    }

    [Fact]
    public void Open_RejectsUnreadablePathWithoutCreatingFile()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("missing.mjr");

        ReplayRejectedException exception =
            Assert.Throws<ReplayRejectedException>(() => ReplaySource.Open(path, RealContent.Value));

        Assert.Equal(ReplayRejectionKind.Unreadable, exception.Kind);
        Assert.Contains(path, exception.Detail);
        Assert.Contains(exception.Detail, exception.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Open_RejectsBadMagicAsFormatAndLeavesBytesUnchanged()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteCompletedReplay(temp, "bad-magic.mjr");
        byte[] bytes = File.ReadAllBytes(path);
        bytes[0] = (byte)'X';
        File.WriteAllBytes(path, bytes);
        byte[] before = File.ReadAllBytes(path);

        ReplayRejectedException exception =
            Assert.Throws<ReplayRejectedException>(() => ReplaySource.Open(path, RealContent.Value));

        Assert.Equal(ReplayRejectionKind.Format, exception.Kind);
        Assert.Contains("Magic", exception.Detail);
        Assert.Contains(exception.Detail, exception.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Open_MapsFormatVersionMismatchToFormatNotProtocolVersion()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteCompletedReplay(temp, "bad-format-version.mjr");
        byte[] bytes = File.ReadAllBytes(path);
        bytes[4] = 1;
        bytes[5] = 0;
        File.WriteAllBytes(path, bytes);
        byte[] before = File.ReadAllBytes(path);

        ReplayRejectedException exception =
            Assert.Throws<ReplayRejectedException>(() => ReplaySource.Open(path, RealContent.Value));

        Assert.Equal(ReplayRejectionKind.Format, exception.Kind);
        Assert.Contains("UnsupportedVersion", exception.Detail);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Open_RejectsProtocolVersionMismatchAndLeavesBytesUnchanged()
    {
        using ReplayTempDirectory temp = new();
        ReplayHeader header = HeaderWith(
            RealContent.Value.ContentHash,
            protocolVersion: (ushort)(ProtocolVersion.Value + 1));
        string path = WriteSingleRoundFile(temp, "protocol.mjr", header);
        byte[] before = File.ReadAllBytes(path);

        ReplayRejectedException exception =
            Assert.Throws<ReplayRejectedException>(() => ReplaySource.Open(path, RealContent.Value));

        Assert.Equal(ReplayRejectionKind.ProtocolVersion, exception.Kind);
        Assert.Contains("协议版本不匹配", exception.Detail);
        Assert.Contains(exception.Detail, exception.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Open_RejectsRulesVersionMismatchAndLeavesBytesUnchanged()
    {
        using ReplayTempDirectory temp = new();
        ReplayHeader header = HeaderWith(
            RealContent.Value.ContentHash,
            rulesVersion: (ushort)(RulesVersion.Value + 1));
        string path = WriteSingleRoundFile(temp, "rules.mjr", header);
        byte[] before = File.ReadAllBytes(path);

        ReplayRejectedException exception =
            Assert.Throws<ReplayRejectedException>(() => ReplaySource.Open(path, RealContent.Value));

        Assert.Equal(ReplayRejectionKind.RulesVersion, exception.Kind);
        Assert.Contains("规则版本不匹配", exception.Detail);
        Assert.Contains(exception.Detail, exception.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Open_RejectsContentHashDifferingOnlyAfterFirstEightBytes()
    {
        using ReplayTempDirectory temp = new();

        // 复制真实摘要后只翻转第 20 字节（0 基）：前 8 字节与真实值相同，只比前 8 字节的实现会漏放。
        byte[] nearlyMatchingHash = RealContent.Value.ContentHash.ToArray();
        nearlyMatchingHash[20] ^= 0xFF;
        string path = WriteSingleRoundFile(temp, "content-late-byte.mjr", HeaderWith(nearlyMatchingHash));
        byte[] before = File.ReadAllBytes(path);
        string expectedPrefix = Convert.ToHexStringLower(RealContent.Value.ContentHash.Span)[..8];
        string actualPrefix = Convert.ToHexStringLower(nearlyMatchingHash.AsSpan())[..8];

        ReplayRejectedException exception =
            Assert.Throws<ReplayRejectedException>(() => ReplaySource.Open(path, RealContent.Value));

        Assert.Equal(expectedPrefix, actualPrefix);
        Assert.Equal(ReplayRejectionKind.ContentHash, exception.Kind);
        Assert.Contains(expectedPrefix, exception.Detail);
        Assert.Contains(exception.Detail, exception.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Open_AcceptsReplayWhenAllThirtyTwoHashBytesMatch()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteCompletedReplay(temp, "content-match.mjr");
        byte[] before = File.ReadAllBytes(path);

        using ReplaySource source = ReplaySource.Open(path, RealContent.Value);

        Assert.Equal(6, source.FrameCount);
        Assert.Equal(9, source.Frames.Count);
        Assert.Equal(ReplayTestData.DefaultTickRate, source.TickRate);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Open_ChecksProtocolVersionBeforeContentHash()
    {
        using ReplayTempDirectory temp = new();

        // 协议版本与内容摘要同时不符：§3.3 的映射顺序要求先报 ProtocolVersion。
        ReplayHeader header = HeaderWith(
            DiffersFromRealContentHash(),
            protocolVersion: (ushort)(ProtocolVersion.Value + 1));
        string path = WriteSingleRoundFile(temp, "protocol-and-content.mjr", header);
        byte[] before = File.ReadAllBytes(path);

        ReplayRejectedException exception =
            Assert.Throws<ReplayRejectedException>(() => ReplaySource.Open(path, RealContent.Value));

        Assert.Equal(ReplayRejectionKind.ProtocolVersion, exception.Kind);
        Assert.Contains("协议版本不匹配", exception.Detail);
        Assert.Contains(exception.Detail, exception.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Open_ChecksMagicBeforeContentHash()
    {
        using ReplayTempDirectory temp = new();

        // 坏 Magic 与内容摘要同时不符：结构校验先于摘要比对，映射为 Format。
        string path = WriteSingleRoundFile(
            temp,
            "magic-and-content.mjr",
            HeaderWith(DiffersFromRealContentHash()));
        byte[] bytes = File.ReadAllBytes(path);
        bytes[0] = (byte)'X';
        File.WriteAllBytes(path, bytes);
        byte[] before = File.ReadAllBytes(path);

        ReplayRejectedException exception =
            Assert.Throws<ReplayRejectedException>(() => ReplaySource.Open(path, RealContent.Value));

        Assert.Equal(ReplayRejectionKind.Format, exception.Kind);
        Assert.Contains("Magic", exception.Detail);
        Assert.Contains(exception.Detail, exception.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Open_RejectsRoundStartTickBeyondIntFrameRangeAsFormat()
    {
        using ReplayTempDirectory temp = new();
        long beyondIntRange = (long)int.MaxValue + 1;
        string path = temp.PathOf("start-tick-beyond-int.mjr");
        using (ReplayWriter writer = ReplayWriter.Create(path, HeaderWith(RealContent.Value.ContentHash)))
        {
            writer.MarkRoundStarted(1, 0);
            writer.Append(0, ReplayTestData.SyncBanker(1, 0, 0));
            writer.Append(1, ReplayTestData.SyncReveal(2, Mahjong.Core.Rules.ZoneKind.Hand, 0, 0, 1, Mahjong.Session.Sync.RevealReason.Showdown));
            writer.MarkRoundEnded(ReplayTestData.MakeRoundResult(1, 0, 10, -5, -3, -2));
            writer.Close([new ReplayRound(1, beyondIntRange, 0, [0, 0, 0, 0])], ReplayTestData.FinalStateHash);
        }

        // 结构层放行：Index 的 startTick 不在 ReplayValidation 的校验项内，由 ReplaySource 的帧号域校验拦截。
        using (ReplayReader reader = ReplayReader.Open(path))
        {
            Assert.Equal(beyondIntRange, Assert.Single(reader.Rounds).StartTick);
        }

        byte[] before = File.ReadAllBytes(path);
        ReplayRejectedException exception =
            Assert.Throws<ReplayRejectedException>(() => ReplaySource.Open(path, RealContent.Value));

        Assert.Equal(ReplayRejectionKind.Format, exception.Kind);
        Assert.Contains("局首帧号", exception.Detail);
        Assert.Contains(beyondIntRange.ToString(CultureInfo.InvariantCulture), exception.Detail);
        Assert.Contains(exception.Detail, exception.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Open_RejectsNegativeRoundStartTickAsFormat()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteSingleRoundFile(temp, "start-tick-negative.mjr", HeaderWith(RealContent.Value.ContentHash));
        byte[] bytes = File.ReadAllBytes(path);
        (long indexOffset, _, _, _) = ReplayTestData.ReadTrailer(bytes);

        // Index 首字节为局数，其后是 roundNo 1B 与 startTick 8B：把 startTick 改成 -1。
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan((int)indexOffset + 2, 8), -1L);
        File.WriteAllBytes(path, bytes);
        byte[] before = File.ReadAllBytes(path);

        ReplayRejectedException exception =
            Assert.Throws<ReplayRejectedException>(() => ReplaySource.Open(path, RealContent.Value));

        Assert.Equal(ReplayRejectionKind.Format, exception.Kind);
        Assert.Contains("局首帧号", exception.Detail);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Open_RejectsMissingArguments()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteCompletedReplay(temp);

        Assert.Throws<ArgumentNullException>(() => ReplaySource.Open(null!, RealContent.Value));
        Assert.Throws<ArgumentException>(() => ReplaySource.Open("   ", RealContent.Value));
        Assert.Throws<ArgumentNullException>(() => ReplaySource.Open(path, null!));
    }

    [Fact]
    public void Dispose_IsIdempotentAndKeepsFrameDataReadable()
    {
        using ReplayTempDirectory temp = new();
        string path = WriteCompletedReplay(temp);
        ReplaySource source = ReplaySource.Open(path, RealContent.Value);

        source.Dispose();
        source.Dispose();

        Assert.Equal(9, source.Frames.Count);
    }

    [Fact]
    public void EmptyCompletedReplay_ExposesZeroFramesAndNoPlayableFrame()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("empty.mjr");
        using (ReplayWriter writer = ReplayWriter.Create(path, HeaderWith(RealContent.Value.ContentHash)))
        {
            writer.Close(ReplayTestData.FinalStateHash);
        }

        using ReplaySource source = ReplaySource.Open(path, RealContent.Value);

        Assert.True(source.IsCompleted);
        Assert.Equal(0, source.FrameCount);
        Assert.Empty(source.Frames);
        Assert.Equal(-1, source.LastPlayableFrame);
        Assert.Empty(source.SeekToFrame(0));
        Assert.Empty(source.SeekToFrame(5));
    }

    /// <summary>
    /// 造一份正常收尾的两局回放：tick 0–5 各成一层顶层帧，共 6 帧；
    /// 局 1 局首帧 0、局 2 局首帧 3；展开后共 9 条同步记录。
    /// </summary>
    private static string WriteCompletedReplay(ReplayTempDirectory temp, string name = "two-round.mjr")
    {
        string path = temp.PathOf(name);
        using ReplayWriter writer = ReplayWriter.Create(path, HeaderWith(RealContent.Value.ContentHash));
        long seq = 1;

        writer.MarkRoundStarted(1, 0);
        writer.Append(0, ReplayTestData.SyncSeatState(seq++, 0, SeatState.Online));
        writer.Append(0, ReplayTestData.SyncBanker(seq++, 0, 0));

        writer.Append(1, ReplayTestData.SyncReveal(seq++, Mahjong.Core.Rules.ZoneKind.Hand, 0, 0, 21, Mahjong.Session.Sync.RevealReason.Deal));
        writer.Append(1, ReplayTestData.SyncReveal(seq++, Mahjong.Core.Rules.ZoneKind.Hand, 0, 13, 22, Mahjong.Session.Sync.RevealReason.Draw));
        writer.Append(1, ReplayTestData.SyncAnswer(seq++, 1, 0, Mahjong.Core.Flow.CommandVerb.Discard, 0, 1));

        writer.Append(2, ReplayTestData.SyncReveal(seq++, Mahjong.Core.Rules.ZoneKind.Hand, 0, 0, 21, Mahjong.Session.Sync.RevealReason.Showdown));
        writer.MarkRoundEnded(ReplayTestData.MakeRoundResult(1, 0, 10, -5, -3, -2));

        writer.MarkRoundStarted(2, 3);
        writer.Append(3, ReplayTestData.SyncReveal(seq++, Mahjong.Core.Rules.ZoneKind.Hand, 0, 0, 23, Mahjong.Session.Sync.RevealReason.Deal));
        writer.Append(4, ReplayTestData.SyncReveal(seq++, Mahjong.Core.Rules.ZoneKind.Hand, 0, 0, 23, Mahjong.Session.Sync.RevealReason.Showdown));
        writer.MarkRoundEnded(ReplayTestData.MakeRoundResult(2, -1, 0, 0, 0, 0));

        writer.Append(5, ReplayTestData.SyncSeatState(seq, 0, SeatState.Offline));

        writer.Close(ReplayTestData.FinalStateHash);
        return path;
    }

    /// <summary>造一份未完成收尾的两局回放：第 1 局已完成（帧 0–1），第 2 局仅开局（帧 2）。</summary>
    private static string WriteAbortedReplayWithRoundEnded(ReplayTempDirectory temp)
    {
        string path = temp.PathOf("aborted-round-end.mjr");
        using ReplayWriter writer = ReplayWriter.Create(path, HeaderWith(RealContent.Value.ContentHash));
        writer.MarkRoundStarted(1, 0);
        writer.Append(0, ReplayTestData.SyncBanker(1, 0, 0));
        writer.Append(1, ReplayTestData.SyncReveal(2, Mahjong.Core.Rules.ZoneKind.Hand, 0, 0, 21, Mahjong.Session.Sync.RevealReason.Showdown));
        writer.MarkRoundEnded(ReplayTestData.MakeRoundResult(1, 0, 10, -5, -3, -2));
        writer.MarkRoundStarted(2, 2);
        writer.Append(2, ReplayTestData.SyncReveal(3, Mahjong.Core.Rules.ZoneKind.Hand, 0, 0, 22, Mahjong.Session.Sync.RevealReason.Deal));
        writer.Abort("测试注入的未完成收尾。");
        return path;
    }

    /// <summary>造一份未完成收尾、且没有任何局结束的回放：两层顶层帧。</summary>
    private static string WriteAbortedReplayWithoutRoundEnded(ReplayTempDirectory temp)
    {
        string path = temp.PathOf("aborted-no-round-end.mjr");
        using ReplayWriter writer = ReplayWriter.Create(path, HeaderWith(RealContent.Value.ContentHash));
        writer.MarkRoundStarted(1, 0);
        writer.Append(0, ReplayTestData.SyncBanker(1, 0, 0));
        writer.Append(1, ReplayTestData.SyncReveal(2, Mahjong.Core.Rules.ZoneKind.Hand, 0, 0, 21, Mahjong.Session.Sync.RevealReason.Deal));
        writer.Abort("测试注入的未完成收尾。");
        return path;
    }

    /// <summary>按给定 Header 造一份结构合法、单局、正常收尾的回放。</summary>
    private static string WriteSingleRoundFile(ReplayTempDirectory temp, string name, ReplayHeader header)
    {
        string path = temp.PathOf(name);
        using (ReplayWriter writer = ReplayWriter.Create(path, header))
        {
            writer.MarkRoundStarted(1, 0);
            writer.Append(0, ReplayTestData.SyncBanker(1, 0, 0));
            writer.Append(1, ReplayTestData.SyncReveal(2, Mahjong.Core.Rules.ZoneKind.Hand, 0, 0, 21, Mahjong.Session.Sync.RevealReason.Showdown));
            writer.MarkRoundEnded(ReplayTestData.MakeRoundResult(1, 0, 10, -5, -3, -2));
            writer.Close(ReplayTestData.FinalStateHash);
        }

        return path;
    }

    /// <summary>与真实内容摘要必然不同的 32 字节：复制真实值后翻转首字节，用于验证拒播优先级。</summary>
    private static byte[] DiffersFromRealContentHash()
    {
        byte[] hash = RealContent.Value.ContentHash.ToArray();
        hash[0] ^= 0xFF;
        return hash;
    }

    /// <summary>按指定内容摘要与可选版本号造 Header；其余字段取测试固定值。</summary>
    private static ReplayHeader HeaderWith(
        ReadOnlyMemory<byte> contentHash,
        ushort? protocolVersion = null,
        ushort? rulesVersion = null) =>
        new(
            protocolVersion ?? ProtocolVersion.Value,
            rulesVersion ?? RulesVersion.Value,
            contentHash,
            ReplayTestData.DefaultTickRate,
            ReplayTestData.DefaultSeed,
            ReplayTestData.DefaultCreatedAtUnixMs,
            ReplayFormat.SeatCount,
            ReplayTestData.Seats(),
            ReplayTestData.Settings());
}
