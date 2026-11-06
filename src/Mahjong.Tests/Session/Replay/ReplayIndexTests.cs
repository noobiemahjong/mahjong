using System.Buffers.Binary;
using Mahjong.Session.Replay;
using Mahjong.Session.Stream;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// Index 段：紧跟 Body、长度 3 + 34n（8 局 275B）、局号 1–8、<c>startTick</c> 单调、
/// 流局 <c>winnerSeat = -1</c>、<c>scoreDelta[4]</c> 净 0、<c>firstFrameOffset</c> 指帧长字段首字节（相对 Body 起点）。
/// 断言按文件字节手读，与 <see cref="ReplayReader.Rounds"/> 双向对照。
/// </summary>
public sealed class ReplayIndexTests
{
    [Fact]
    public void EightRounds_Produce275ByteIndexWithMonotonicStartTicks()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("eight-rounds.mjr");
        ReplayRound[] written = WriteEightRounds(path);

        byte[] file = File.ReadAllBytes(path);
        ReplayHeader.Decode(file, out int headerLength);
        (long indexOffset, int indexLength, int frameCount, byte flags) = ReplayTestData.ReadTrailer(file);
        long[] frameOffsets = ReplayTestData.BodyFrameOffsets(file, headerLength, (int)indexOffset);

        Assert.Equal(275, indexLength);
        Assert.Equal(3 + (34 * 8), indexLength);
        Assert.Equal(81, file.Length - (int)(indexOffset + indexLength));
        Assert.Equal(16, frameCount);
        Assert.Equal(frameCount, frameOffsets.Length);
        Assert.Equal(8, file[(int)indexOffset]);
        Assert.Equal(1, flags);

        int previousStartTick = -1;
        for (int round = 0; round < 8; round++)
        {
            (byte roundNo, long startTick, ulong firstFrameOffset, sbyte winnerSeat, int[] scoreDelta) entry =
                ReplayTestData.ReadIndexEntry(file, (int)indexOffset, round);

            Assert.Equal((byte)(round + 1), entry.roundNo);
            Assert.Equal(round * 2, entry.startTick);
            Assert.True(entry.startTick > previousStartTick);
            previousStartTick = (int)entry.startTick;
            Assert.Equal((ulong)frameOffsets[round * 2], entry.firstFrameOffset);
            Assert.Equal(written[round].WinnerSeat, entry.winnerSeat);
            Assert.Equal(written[round].ScoreDelta, entry.scoreDelta);
            Assert.Equal(0, entry.scoreDelta.Sum());
        }

        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan((int)indexOffset + 1 + (34 * 8), 2)));
    }

    [Fact]
    public void FirstFrameOffset_PointsAtTheFrameLengthFieldRelativeToBodyStart()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("frame-offsets.mjr");
        WriteEightRounds(path);

        byte[] file = File.ReadAllBytes(path);
        ReplayHeader.Decode(file, out int headerLength);
        (long indexOffset, int indexLength, _, _) = ReplayTestData.ReadTrailer(file);

        for (int round = 0; round < 8; round++)
        {
            (_, _, ulong firstFrameOffset, _, _) = ReplayTestData.ReadIndexEntry(file, (int)indexOffset, round);

            int absolute = headerLength + (int)firstFrameOffset;
            Assert.True(absolute < indexOffset);
            uint frameLength = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(absolute, 4));
            Assert.InRange(frameLength, (uint)ReplayFormat.MinFrameLength, (uint)ReplayFormat.MaxFrameLength);
            Assert.Equal(0x01, file[absolute + 4]);
            Assert.Equal((byte)StreamEventKind.Batch, file[absolute + 4]);

            // 局首帧的子帧以 RoundStarted 开头。
            ushort subFrameCount = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(absolute + 5, 2));
            Assert.Equal(1, subFrameCount);
            Assert.Equal((byte)StreamEventKind.RoundStarted, file[absolute + 7]);
        }

        Assert.Equal(3 + (34 * 8), indexLength);
    }

    [Fact]
    public void DrawnRound_RecordsWinnerSeatMinusOneAndZeroDeltas()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("drawn.mjr");
        WriteEightRounds(path);

        byte[] file = File.ReadAllBytes(path);
        (long indexOffset, _, _, _) = ReplayTestData.ReadTrailer(file);

        (byte roundNo, long startTick, ulong firstFrameOffset, sbyte winnerSeat, int[] scoreDelta) drawn =
            ReplayTestData.ReadIndexEntry(file, (int)indexOffset, 4);

        Assert.Equal(5, drawn.roundNo);
        Assert.Equal(8, drawn.startTick);
        Assert.Equal(-1, drawn.winnerSeat);
        Assert.Equal(new[] { 0, 0, 0, 0 }, drawn.scoreDelta);
        Assert.Equal(0xFF, file[(int)indexOffset + 1 + (34 * 4) + 17]);

        using ReplayReader reader = ReplayReader.Open(path);
        Assert.Equal((sbyte)-1, reader.Rounds[4].WinnerSeat);
        Assert.Equal(8, reader.Rounds.Count);
        for (int round = 0; round < reader.Rounds.Count; round++)
        {
            Assert.Equal((byte)(round + 1), reader.Rounds[round].RoundNo);
            Assert.Equal(round * 2, reader.Rounds[round].StartTick);
            Assert.Equal(0, reader.Rounds[round].ScoreDelta.Sum());
        }
    }

    [Fact]
    public void Writer_RejectsNinthRoundStartedFrame()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("nine-rounds.mjr");

        using ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header());
        for (byte round = 1; round <= 8; round++)
        {
            writer.Append(ReplayTestData.Frame(round, round, StreamEventKind.RoundStarted, ReplayTestData.RoundStartedPayload(round)));
        }

        // 第 9 条在封批时才计入 Index（Append 只按 tick 聚批），收尾封批即抛。
        writer.Append(ReplayTestData.Frame(9, 9, StreamEventKind.RoundStarted, ReplayTestData.RoundStartedPayload(1)));

        Assert.Throws<ArgumentException>(() => writer.Close(ReplayTestData.FinalStateHash));
    }

    /// <summary>写 8 局：每局一个 tick 的 RoundStarted 与下一个 tick 的 RoundEnded；第 5 局流局。</summary>
    private static ReplayRound[] WriteEightRounds(string path)
    {
        ReplayRound[] rounds = new ReplayRound[8];

        using ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header());
        for (byte round = 1; round <= 8; round++)
        {
            long startTick = (round - 1) * 2;
            sbyte winnerSeat = round == 5 ? (sbyte)-1 : (sbyte)((round - 1) % 4);
            int[] scoreDelta = new int[4];
            if (winnerSeat >= 0)
            {
                for (int seat = 0; seat < scoreDelta.Length; seat++)
                {
                    scoreDelta[seat] = seat == winnerSeat ? 3 : -1;
                }
            }

            writer.Append(ReplayTestData.Frame(round * 2 - 1, startTick, StreamEventKind.RoundStarted, ReplayTestData.RoundStartedPayload(round)));
            writer.Append(ReplayTestData.Frame(round * 2, startTick + 1, StreamEventKind.RoundEnded, ReplayTestData.RoundEndedPayload(winnerSeat, scoreDelta)));
            rounds[round - 1] = new ReplayRound(round, startTick, winnerSeat, scoreDelta);
        }

        writer.Close(ReplayTestData.FinalStateHash);
        return rounds;
    }
}
