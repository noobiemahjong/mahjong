using System.Security.Cryptography;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// Trailer 的字节与算式：固定 81B、<c>indexOffset + indexLength == length - 81</c>、
/// <c>sha256Body</c> 覆盖 Body 起点至 Index 起点、<c>flags.bit0</c> 为唯一完成标志、全景终态哈希落 32B。
/// </summary>
public sealed class ReplayTrailerTests
{
    [Fact]
    public void Trailer_Is81BytesAndSatisfiesReverseReadEquation()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("trailer.mjr");
        WriteSingleRoundReplay(path);

        byte[] file = File.ReadAllBytes(path);
        ReplayHeader.Decode(file, out int headerLength);
        (long indexOffset, int indexLength, int frameCount, byte flags) = ReplayTestData.ReadTrailer(file);

        Assert.Equal(302, headerLength);
        Assert.Equal(81, file.Length - (int)(indexOffset + indexLength));
        Assert.Equal(81, ReplayFormat.TrailerSize);
        Assert.True(indexOffset >= headerLength);
        Assert.Equal(3 + (34 * 1), indexLength);

        long[] frameOffsets = ReplayTestData.BodyFrameOffsets(file, headerLength, (int)indexOffset);
        Assert.Equal(3, frameCount);
        Assert.Equal(frameCount, frameOffsets.Length);
        Assert.Equal(0, frameOffsets[0]);
        Assert.Equal(1, flags);
    }

    [Fact]
    public void Trailer_Sha256CoversBodyOnly()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("body-hash.mjr");
        WriteSingleRoundReplay(path);

        byte[] file = File.ReadAllBytes(path);
        ReplayHeader.Decode(file, out int headerLength);
        (long indexOffset, int indexLength, _, _) = ReplayTestData.ReadTrailer(file);

        byte[] body = file[headerLength..(int)indexOffset];
        byte[] index = file[(int)indexOffset..(int)(indexOffset + indexLength)];
        byte[] stored = file[^ReplayFormat.ContentHashSize..];

        Assert.NotEmpty(body);
        Assert.Equal(3 + 34, index.Length);
        Assert.Equal(SHA256.HashData(body), stored);
        Assert.NotEqual(SHA256.HashData([.. body, .. index]), stored);
        Assert.NotEqual(SHA256.HashData(file), stored);
    }

    [Fact]
    public void Trailer_FlagsBit0MarksCompletedReplay()
    {
        using ReplayTempDirectory temp = new();
        string completedPath = temp.PathOf("completed.mjr");
        WriteSingleRoundReplay(completedPath);

        byte[] completed = File.ReadAllBytes(completedPath);
        (_, _, _, byte completedFlags) = ReplayTestData.ReadTrailer(completed);
        Assert.Equal(1, completedFlags);
        Assert.Equal(0, completedFlags & 0xFE);

        using (ReplayReader reader = ReplayReader.Open(completedPath))
        {
            Assert.True(reader.IsCompleted);
            Assert.Equal(Convert.FromHexString(ReplayTestData.FinalStateHash), reader.FinalStateHash.ToArray());
        }

        string abortedPath = temp.PathOf("aborted.mjr");
        using (ReplayWriter writer = ReplayWriter.Create(abortedPath, ReplayTestData.Header()))
        {
            writer.Append(1, ReplayTestData.SyncSeatState(1, 0, SeatState.Online));
            writer.MarkRoundStarted(1, 2);
            writer.Append(2, ReplayTestData.SyncBanker(2, 0, 2));
            writer.Abort("注入的失败收尾。");
        }

        byte[] aborted = File.ReadAllBytes(abortedPath);
        (long abortedIndexOffset, int abortedIndexLength, int abortedFrames, byte abortedFlags) = ReplayTestData.ReadTrailer(aborted);
        Assert.Equal(0, abortedFlags);
        Assert.Equal(81, aborted.Length - (int)(abortedIndexOffset + abortedIndexLength));
        Assert.Equal(2, abortedFrames);
        Assert.Equal(new byte[32], aborted[(aborted.Length - 81 + 16)..(aborted.Length - 81 + 48)]);

        using ReplayReader abortedReader = ReplayReader.Open(abortedPath);
        Assert.False(abortedReader.IsCompleted);
        Assert.Equal(2, abortedReader.FrameCount);
        Assert.Equal(new byte[32], abortedReader.FinalStateHash.ToArray());
    }

    [Fact]
    public void Trailer_FinalStateHashIsTheCompletedStateHashBytes()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("final-hash.mjr");
        WriteSingleRoundReplay(path);

        byte[] file = File.ReadAllBytes(path);
        byte[] expected = Convert.FromHexString(ReplayTestData.FinalStateHash);

        Assert.Equal(expected, file[(file.Length - 81 + 16)..(file.Length - 81 + 48)]);

        using ReplayReader reader = ReplayReader.Open(path);
        Assert.Equal(expected, reader.FinalStateHash.ToArray());
    }

    [Fact]
    public void CloseWithCallerRounds_UsesCallerMetadataForRoundFields()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("caller-rounds.mjr");
        ReplayRound[] rounds =
        [
            new ReplayRound(1, 0, 1, [20, -10, -5, -5]),
            new ReplayRound(2, 2, -1, [0, 0, 0, 0]),
        ];

        using (ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header()))
        {
            writer.MarkRoundStarted(1, 1);
            writer.Append(1, ReplayTestData.SyncBanker(1, 0, 1));
            writer.Append(2, ReplayTestData.SyncReveal(2, ZoneKind.Hand, 0, 0, 1, RevealReason.Showdown));
            writer.MarkRoundEnded(ReplayTestData.MakeRoundResult(1, 1, 20, -10, -5, -5));
            writer.MarkRoundStarted(2, 3);
            writer.Append(3, ReplayTestData.SyncReveal(3, ZoneKind.Hand, 0, 0, 2, RevealReason.Deal));
            writer.Append(4, ReplayTestData.SyncReveal(4, ZoneKind.Hand, 0, 0, 2, RevealReason.Showdown));
            writer.MarkRoundEnded(ReplayTestData.MakeRoundResult(2, -1, 0, 0, 0, 0));
            writer.Close(rounds, ReplayTestData.FinalStateHash);
        }

        byte[] file = File.ReadAllBytes(path);
        ReplayHeader.Decode(file, out int headerLength);
        (long indexOffset, int indexLength, _, _) = ReplayTestData.ReadTrailer(file);
        long[] frameOffsets = ReplayTestData.BodyFrameOffsets(file, headerLength, (int)indexOffset);

        Assert.Equal(3 + (34 * 2), indexLength);

        (byte roundNo, long startTick, ulong firstFrameOffset, sbyte winnerSeat, int[] scoreDelta) first =
            ReplayTestData.ReadIndexEntry(file, (int)indexOffset, 0);
        Assert.Equal(1, first.roundNo);
        Assert.Equal(0, first.startTick);
        Assert.Equal((ulong)frameOffsets[0], first.firstFrameOffset);
        Assert.Equal(1, first.winnerSeat);
        Assert.Equal([20, -10, -5, -5], first.scoreDelta);

        (byte roundNo, long startTick, ulong firstFrameOffset, sbyte winnerSeat, int[] scoreDelta) second =
            ReplayTestData.ReadIndexEntry(file, (int)indexOffset, 1);
        Assert.Equal(2, second.roundNo);
        Assert.Equal(2, second.startTick);
        Assert.Equal((ulong)frameOffsets[2], second.firstFrameOffset);
        Assert.Equal(-1, second.winnerSeat);
        Assert.Equal([0, 0, 0, 0], second.scoreDelta);
    }

    [Fact]
    public void CloseWithCallerRounds_RejectsRoundCountMismatch()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("mismatch.mjr");

        using ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header());
        writer.MarkRoundStarted(1, 1);
        writer.Append(1, ReplayTestData.SyncBanker(1, 0, 1));

        Assert.Throws<ArgumentException>(
            () => writer.Close([new ReplayRound(1, 0, -1, [0, 0, 0, 0]), new ReplayRound(2, 1, -1, [0, 0, 0, 0])], ReplayTestData.FinalStateHash));
        Assert.Throws<ArgumentException>(() => writer.Close("not-a-hash"));
    }

    private static void WriteSingleRoundReplay(string path)
    {
        using ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header());
        writer.Append(0, ReplayTestData.SyncSeatState(1, 0, SeatState.Online));
        writer.MarkRoundStarted(1, 1);
        writer.Append(1, ReplayTestData.SyncBanker(2, 0, 1));
        writer.Append(2, ReplayTestData.SyncReveal(3, ZoneKind.Hand, 0, 0, 21, RevealReason.Draw));
        writer.MarkRoundEnded(ReplayTestData.MakeRoundResult(1, 0, 10, -5, -3, -2));
        writer.Close(ReplayTestData.FinalStateHash);
    }
}
