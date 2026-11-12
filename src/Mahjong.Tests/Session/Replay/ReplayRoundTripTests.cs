using System.Buffers.Binary;
using Mahjong.Session.Replay;
using Mahjong.Session.Stream;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 写→读往返：帧序、帧种类与 payload 逐字节一致；Batch 子帧按写入顺序展开并共享顶层帧序号。
/// 覆盖全部可入回放的事件种类（Deal 只作子帧，HandSync 不入回放，网络专有的 Reveal/HandCount 由录制器跳过），
/// 同时压到读侧按事件布局切分子帧的每一支。
/// </summary>
public sealed class ReplayRoundTripTests
{
    [Fact]
    public void WriteThenRead_RoundTripsEveryFrameKindInOrder()
    {
        using ReplayTempDirectory temp = new();
        ReplayHeader header = ReplayTestData.Header();
        StreamFrame[] frames = AllKindFrames();
        ReplayRound[] rounds = [new ReplayRound(1, 0, 2, [10, -5, -3, -2])];
        string path = temp.PathOf("round-trip.mjr");

        using (ReplayWriter writer = ReplayWriter.Create(path, header))
        {
            foreach (StreamFrame frame in frames)
            {
                writer.Append(frame);
            }

            writer.Close(rounds, ReplayTestData.FinalStateHash);
        }

        // 首帧的原始字节：同一 tick 批内 RoundStarted 居首、Deal 紧随其后（生产顺序）。
        byte[] file = File.ReadAllBytes(path);
        ReplayHeader.Decode(file, out int headerLength);
        Assert.Equal((byte)StreamEventKind.Batch, file[headerLength + 4]);
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(headerLength + 5, 2)));
        Assert.Equal((byte)StreamEventKind.RoundStarted, file[headerLength + 7]);
        Assert.Equal((byte)StreamEventKind.Deal, file[headerLength + 7 + 1 + 5]);

        using ReplayReader reader = ReplayReader.Open(path);

        Assert.Equal(4, reader.FrameCount);
        IReadOnlyList<ReplayFrame> read = reader.ReadAll();
        Assert.Equal(frames.Length, read.Count);
        for (int index = 0; index < frames.Length; index++)
        {
            Assert.Equal(frames[index].Kind, read[index].Kind);
            Assert.Equal(frames[index].Payload.ToArray(), read[index].Payload.ToArray());
        }

        Assert.Equal(new[] { 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 2, 3 }, read.Select(frame => frame.FrameIndex));

        Assert.Equal(header.Seed, reader.Header.Seed);
        Assert.Equal(header.CreatedAtUnixMs, reader.Header.CreatedAtUnixMs);
        Assert.Equal(header.ContentHash.ToArray(), reader.Header.ContentHash.ToArray());
        ReplayRound round = Assert.Single(reader.Rounds);
        Assert.Equal(rounds[0].RoundNo, round.RoundNo);
        Assert.Equal(rounds[0].StartTick, round.StartTick);
        Assert.Equal(rounds[0].WinnerSeat, round.WinnerSeat);
        Assert.Equal(rounds[0].ScoreDelta, round.ScoreDelta);
        Assert.True(reader.IsCompleted);
        Assert.Equal(Convert.FromHexString(ReplayTestData.FinalStateHash), reader.FinalStateHash.ToArray());

        // 录制面：同一全景流再补 0x1B/0x1C 两条网络专有事件（tick 3，与 RoundEnded 同批），
        // 经 ReplayRecorder 后 Body 顶层帧与展开帧都不含这两种类型。
        string recordedPath = temp.PathOf("recorded.mjr");
        StreamFrame[] panorama =
        [
            .. frames.Where(frame => frame.Tick < 3),
            ReplayTestData.Frame(13, 3, StreamEventKind.Reveal, [0x02, 0x01, 0x15, 0x00]),
            ReplayTestData.Frame(14, 3, StreamEventKind.HandCount, [0x02, 0x01]),
            .. frames.Where(frame => frame.Tick >= 3),
        ];
        using (ReplayRecorder recorder = new(ReplayWriter.Create(recordedPath, header)))
        {
            foreach (StreamFrame frame in panorama)
            {
                recorder.Write(frame);
            }

            recorder.Complete(ReplayTestData.FinalStateHash);
        }

        byte[] recordedFile = File.ReadAllBytes(recordedPath);
        ReplayHeader.Decode(recordedFile, out int recordedHeaderLength);
        (long recordedIndexOffset, _, int recordedFrameCount, _) = ReplayTestData.ReadTrailer(recordedFile);
        long[] recordedOffsets = ReplayTestData.BodyFrameOffsets(recordedFile, recordedHeaderLength, (int)recordedIndexOffset);

        Assert.Equal(4, recordedFrameCount);
        Assert.Equal(4, recordedOffsets.Length);
        Assert.All(
            recordedOffsets,
            offset =>
            {
                byte type = recordedFile[recordedHeaderLength + (int)offset + 4];
                Assert.NotEqual((byte)StreamEventKind.Reveal, type);
                Assert.NotEqual((byte)StreamEventKind.HandCount, type);
            });

        using ReplayReader recorded = ReplayReader.Open(recordedPath);
        IReadOnlyList<ReplayFrame> recordedFrames = recorded.ReadAll();

        // 跳过发生在上游：两条事件既不产顶层帧，也不进 Batch 子帧，展开后的种类与 payload 与 12 条 M1 事件逐一相同。
        Assert.Equal(frames.Length, recordedFrames.Count);
        Assert.DoesNotContain(recordedFrames, frame => frame.Kind is StreamEventKind.Reveal or StreamEventKind.HandCount);
        for (int index = 0; index < frames.Length; index++)
        {
            Assert.Equal(frames[index].Kind, recordedFrames[index].Kind);
            Assert.Equal(frames[index].Payload.ToArray(), recordedFrames[index].Payload.ToArray());
        }
    }

    [Fact]
    public void SameTickFrames_ShareTopLevelFrameIndexAndKeepSubFrameOrder()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("same-tick.mjr");
        StreamFrame[] frames =
        [
            ReplayTestData.Frame(1, 7, StreamEventKind.Discarded, ReplayTestData.DiscardedPayload(2, 3, 21)),
            ReplayTestData.Frame(2, 7, StreamEventKind.SeatStateChanged, ReplayTestData.SeatStateChangedPayload(2, 1)),
            ReplayTestData.Frame(3, 7, StreamEventKind.HorseRevealed, ReplayTestData.HorseRevealedPayload(2, 21)),
        ];

        using (ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header()))
        {
            foreach (StreamFrame frame in frames)
            {
                writer.Append(frame);
            }

            writer.Close(ReplayTestData.FinalStateHash);
        }

        using ReplayReader reader = ReplayReader.Open(path);

        Assert.Equal(1, reader.FrameCount);
        IReadOnlyList<ReplayFrame> read = reader.ReadAll();
        Assert.Equal(3, read.Count);
        Assert.All(read, frame => Assert.Equal(0, frame.FrameIndex));
        Assert.Equal(
            new[] { StreamEventKind.Discarded, StreamEventKind.SeatStateChanged, StreamEventKind.HorseRevealed },
            read.Select(frame => frame.Kind));
        Assert.Equal(frames[0].Payload.ToArray(), read[0].Payload.ToArray());
        Assert.Equal(frames[1].Payload.ToArray(), read[1].Payload.ToArray());
        Assert.Equal(frames[2].Payload.ToArray(), read[2].Payload.ToArray());
    }

    [Fact]
    public void EmptyReplay_RoundTripsAsZeroFrames()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("empty.mjr");

        using (ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header()))
        {
            writer.Close(ReplayTestData.FinalStateHash);
        }

        using ReplayReader reader = ReplayReader.Open(path);

        Assert.Equal(0, reader.FrameCount);
        Assert.Empty(reader.ReadAll());
        Assert.Empty(reader.Rounds);
        Assert.True(reader.IsCompleted);
        Assert.Equal(Convert.FromHexString(ReplayTestData.FinalStateHash), reader.FinalStateHash.ToArray());
    }

    [Fact]
    public void GetFramesFrom_SlicesByTopLevelFrameIndex()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("slice.mjr");
        StreamFrame[] frames = AllKindFrames();

        using (ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header()))
        {
            foreach (StreamFrame frame in frames)
            {
                writer.Append(frame);
            }

            writer.Close(ReplayTestData.FinalStateHash);
        }

        using ReplayReader reader = ReplayReader.Open(path);

        Assert.Equal(frames.Length, reader.GetFramesFrom(0).Count);

        IReadOnlyList<ReplayFrame> fromSecond = reader.GetFramesFrom(2);
        Assert.Equal(2, fromSecond.Count);
        Assert.Equal(new[] { 2, 3 }, fromSecond.Select(frame => frame.FrameIndex));
        Assert.Equal(
            new[] { StreamEventKind.RoundEnded, StreamEventKind.GameEnded },
            fromSecond.Select(frame => frame.Kind));

        Assert.Equal(10, reader.GetFramesFrom(1).Count);
        Assert.Empty(reader.GetFramesFrom(4));
        Assert.Empty(reader.GetFramesFrom(99));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.GetFramesFrom(-1));
    }

    [Fact]
    public void ReadingTwice_YieldsIdenticalFrames()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.Write("twice.mjr", ReplayTestData.ValidReplayBytes());

        using ReplayReader reader = ReplayReader.Open(path);

        IReadOnlyList<ReplayFrame> first = reader.ReadAll();
        IReadOnlyList<ReplayFrame> second = reader.ReadAll();

        Assert.Equal(first.Select(frame => frame.Kind), second.Select(frame => frame.Kind));
        Assert.Equal(
            first.Select(frame => Convert.ToHexString(frame.Payload.Span)),
            second.Select(frame => Convert.ToHexString(frame.Payload.Span)));
    }

    /// <summary>
    /// 12 个子帧分布在 4 个 tick：tick 1 开局与发牌（RoundStarted 居首）、tick 2 一回合的全套动作、tick 3 结算、tick 4 终局。
    /// seq 与生产顺序一致：同 tick 批内事件按 seq 升序，帧序即 seq 升序。
    /// </summary>
    private static StreamFrame[] AllKindFrames() =>
    [
        ReplayTestData.Frame(1, 1, StreamEventKind.RoundStarted, ReplayTestData.RoundStartedPayload()),
        ReplayTestData.Frame(2, 1, StreamEventKind.Deal, ReplayTestData.DealPayload(0, 1, 2, 3)),
        ReplayTestData.Frame(3, 2, StreamEventKind.TurnStarted, ReplayTestData.TurnStartedPayload(0, 600)),
        ReplayTestData.Frame(4, 2, StreamEventKind.Drew, ReplayTestData.DrewPayload(0, 21, 83)),
        ReplayTestData.Frame(5, 2, StreamEventKind.Discarded, ReplayTestData.DiscardedPayload(0, 0, 21)),
        ReplayTestData.Frame(6, 2, StreamEventKind.Meld, ReplayTestData.MeldPayload(1, 2, 0, 17, 18)),
        ReplayTestData.Frame(7, 2, StreamEventKind.RequestOpened, ReplayTestData.RequestOpenedPayload(7, 2, 4, 0x0005, 615)),
        ReplayTestData.Frame(8, 2, StreamEventKind.RequestClosed, ReplayTestData.RequestClosedAnsweredPayload(9, 1, 2, 4, 21)),
        ReplayTestData.Frame(9, 2, StreamEventKind.SeatStateChanged, ReplayTestData.SeatStateChangedPayload(2, 2)),
        ReplayTestData.Frame(10, 2, StreamEventKind.HorseRevealed, ReplayTestData.HorseRevealedPayload(2, 21)),
        ReplayTestData.Frame(11, 3, StreamEventKind.RoundEnded, ReplayTestData.RoundEndedPayload(2, 10, -5, -3, -2)),
        ReplayTestData.Frame(12, 4, StreamEventKind.GameEnded, ReplayTestData.GameEndedPayload(ReplayTestData.ReplayId, 10, -5, -3, -2)),
    ];
}
