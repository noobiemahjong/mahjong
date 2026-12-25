using System.Security.Cryptography;
using Mahjong.Core.Rules;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// C4 / Trailer 完整校验：flags.bit0 = 1、sha256Body 仅覆盖 Body 且重算相等、
/// 全景流 Seq 1..N 严格连续、零未摸牌墙（<see cref="ZoneKind.Wall"/>）揭示、零 <see cref="SeatControlKind.UiAttachMode"/> 控制帧。
/// </summary>
public sealed class ReplayGoldenTrailerTests
{
    [Fact]
    public void Trailer_BodyHashAndPanoramaStreamInvariants_AreIntact()
    {
        byte[] file = ReplayGoldenFixture.ReadBytes();
        ReplayHeader.Decode(file, out int headerLength);
        (long indexOffset, int indexLength, int trailerFrameCount, byte flags) = ReplayTestData.ReadTrailer(file);

        Assert.Equal(ReplayFormat.TrailerSize, file.Length - (int)(indexOffset + indexLength));
        Assert.Equal(ReplayFormat.IndexFixedSize + (ReplayGoldenFixture.RoundCount * ReplayFormat.IndexEntrySize), indexLength);
        Assert.Equal(ReplayGoldenFixture.FrameCount, trailerFrameCount);
        Assert.Equal(1, flags & 0x01);
        Assert.Equal(0, flags & 0xFE);

        int trailerOffset = file.Length - ReplayFormat.TrailerSize;
        byte[] sha256Body = file[(trailerOffset + 49)..(trailerOffset + 81)];
        byte[] body = file[headerLength..(int)indexOffset];
        byte[] index = file[(int)indexOffset..(int)(indexOffset + indexLength)];
        Assert.NotEmpty(body);
        Assert.Equal(SHA256.HashData(body), sha256Body);
        Assert.NotEqual(SHA256.HashData(file), sha256Body);
        Assert.NotEqual(SHA256.HashData([.. body, .. index]), sha256Body);

        using ReplayReader reader = ReplayReader.Open(ReplayGoldenFixture.FilePath);
        Assert.True(reader.IsCompleted);
        IReadOnlyList<ReplayFrame> frames = reader.ReadAll();
        Assert.Equal(ReplayGoldenFixture.ExpandedFrameCount, frames.Count);

        long expectedSeq = 1;
        for (int i = 0; i < frames.Count; i++)
        {
            SyncRecord record = frames[i].Record;
            Assert.Equal(expectedSeq, record.Seq);
            expectedSeq++;

            if (record.Kind == SyncKind.CardReveal)
            {
                Assert.NotEqual(ZoneKind.Wall, record.CardReveal.Zone);
            }
            else if (record.Kind == SyncKind.SeatControl)
            {
                Assert.Equal(SeatControlKind.SeatState, record.SeatControl.ControlKind);
            }
        }
    }
}
