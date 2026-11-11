using System.Security.Cryptography;
using System.Text;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Stream;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 断言 5：Trailer 完整——flags.bit0 = 1、sha256Body 覆盖 Body 且重算相等、GameEnded payload 37B。
/// T-4 §1 的「首字节 0x10」按 CR-M1SPEC-13 落地为 replayIdLen 前缀：payload 偏移 20 == 0x10，
/// 其后 16 字节为小写 hex；37B 判据保留，Trailer 各字段直接读文件原始字节。
/// </summary>
public sealed class ReplayGoldenTrailerTests
{
    [Fact]
    public void Trailer_FlagsBodyHashAndGameEndedPayload_AreIntact()
    {
        byte[] file = ReplayGoldenFixture.ReadBytes();
        ReplayHeader.Decode(file, out int headerLength);
        (long indexOffset, int indexLength, int trailerFrameCount, byte flags) = ReplayTestData.ReadTrailer(file);

        Assert.Equal(ReplayFormat.SinglePlayerHeaderSize, headerLength);
        Assert.Equal(ReplayFormat.TrailerSize, file.Length - (int)(indexOffset + indexLength));
        Assert.Equal(ReplayFormat.MaxIndexSize, indexLength);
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
        ReplayFrame gameEnded = Assert.Single(reader.ReadAll(), frame => frame.Kind == StreamEventKind.GameEnded);

        ReadOnlySpan<byte> payload = gameEnded.Payload.Span;
        Assert.Equal(37, payload.Length);
        Assert.Equal((byte)0x10, payload[20]);
        for (int offset = 21; offset < payload.Length; offset++)
        {
            byte value = payload[offset];
            bool lowercaseHex = (value >= (byte)'0' && value <= (byte)'9')
                || (value >= (byte)'a' && value <= (byte)'f');
            Assert.True(lowercaseHex, "replayId 第 " + (offset - 21) + " 字节不是小写十六进制。");
        }

        GameEndedPayload decoded = SessionEventPayloadReader.ReadGameEnded(ToSessionEvent(gameEnded));
        Assert.Equal(16, decoded.ReplayId.Length);
        Assert.Matches("^[0-9a-f]{16}$", decoded.ReplayId);
        Assert.Equal(Encoding.ASCII.GetString(payload[21..]), decoded.ReplayId);
        Assert.Equal(0, decoded.TotalScores.Sum());
    }

    /// <summary>把回放帧还原成会话事件：两域事件种类数值不同，映射只走 <c>StreamKindMap</c>。</summary>
    /// <param name="frame">回放展开帧。</param>
    /// <returns>种类与 payload 对齐的会话事件。</returns>
    private static SessionEvent ToSessionEvent(ReplayFrame frame) =>
        new(0, frame.FrameIndex, StreamKindMap.ToSession(frame.Kind), frame.Payload);
}
