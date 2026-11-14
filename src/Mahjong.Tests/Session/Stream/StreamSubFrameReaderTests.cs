using System.Buffers.Binary;
using Mahjong.Session.Stream;
using Xunit;

namespace Mahjong.Tests.Session.Stream;

/// <summary>
/// 子帧读取器契约（T-2c §4 D1）：<c>[u8 type][payload]</c> 无长度前缀，payload 长度由种类与自带计数字段决定；
/// 回放档接受 0x03 与 0x10–0x1C，实时档再加 0x04；未知类型两档都拒。
/// <c>Deal</c>/<c>HandSync</c> 另读可见性策略：本座可见为全量 2 + 2×count，不可见为 2 字节降级形态（与 0x1C 同布局）；
/// <c>Reveal</c> 恒全量、<c>HandCount</c> 恒 2 字节，都不读策略。长度表逐类核对，payload 必须是入参内存的切片（不复制）。
/// </summary>
public sealed class StreamSubFrameReaderTests
{
    [Theory]
    [InlineData(0x10, 5)]
    [InlineData(0x11, 9)]
    [InlineData(0x12, 7)]
    [InlineData(0x13, 5)]
    [InlineData(0x15, 20)]
    [InlineData(0x17, 19)]
    [InlineData(0x19, 2)]
    [InlineData(0x1A, 3)]
    [InlineData(0x1C, 2)]
    public void FixedLengthKinds_ConsumeTypePlusPayload(int typeValue, int payloadLength)
    {
        byte type = (byte)typeValue;
        int window = 1 + payloadLength;
        byte[] buffer = new byte[window + 3];
        buffer[0] = type;

        Assert.True(StreamSubFrameReader.TryRead(
            buffer,
            0,
            window,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out int consumed,
            out byte eventType,
            out ReadOnlyMemory<byte> payload,
            out SubFrameError error,
            out int requiredBytes));

        Assert.Equal(SubFrameError.None, error);
        Assert.Equal(0, requiredBytes);
        Assert.Equal(type, eventType);
        Assert.Equal(window, consumed);
        Assert.Equal(payloadLength, payload.Length);

        // 原内存切片：同一数组、同一起点与长度，未复制。
        Assert.True(payload.Equals((ReadOnlyMemory<byte>)buffer.AsMemory(1, payloadLength)));
    }

    [Theory]
    [InlineData(0x03, 0)]
    [InlineData(0x03, 1)]
    [InlineData(0x03, 255)]
    [InlineData(0x04, 0)]
    [InlineData(0x04, 4)]
    [InlineData(0x04, 255)]
    public void DealAndHandSync_LengthIsTwoPlusTwiceCount(int typeValue, int count)
    {
        byte type = (byte)typeValue;
        int payloadLength = 2 + (count * 2);
        byte[] buffer = new byte[1 + payloadLength];
        buffer[0] = type;
        buffer[1] = 0x02;
        buffer[2] = (byte)count;

        Assert.True(StreamSubFrameReader.TryRead(
            buffer,
            0,
            buffer.Length,
            SubFrameProfile.Live,
            VisibilityPolicy.ForSeat(0x02),
            out int consumed,
            out byte eventType,
            out ReadOnlyMemory<byte> payload,
            out SubFrameError error,
            out _));

        Assert.Equal(SubFrameError.None, error);
        Assert.Equal(type, eventType);
        Assert.Equal(1 + payloadLength, consumed);
        Assert.Equal(payloadLength, payload.Length);
        Assert.Equal(count, payload.Span[1]);
    }

    [Theory]
    [InlineData(0x14, 0)]
    [InlineData(0x14, 1)]
    [InlineData(0x14, 255)]
    [InlineData(0x1B, 0)]
    [InlineData(0x1B, 2)]
    [InlineData(0x1B, 255)]
    public void MeldAndReveal_LengthFollowsEmbeddedCount(int typeValue, int count)
    {
        byte type = (byte)typeValue;
        bool isMeld = type == (byte)StreamEventKind.Meld;
        int payloadLength = isMeld ? 4 + (count * 2) : 2 + (count * 2);
        byte[] buffer = new byte[1 + payloadLength];
        buffer[0] = type;
        buffer[1] = 0x02;
        buffer[isMeld ? 3 : 2] = (byte)count;

        Assert.True(StreamSubFrameReader.TryRead(
            buffer,
            0,
            buffer.Length,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForSpectator(),
            out int consumed,
            out byte eventType,
            out ReadOnlyMemory<byte> payload,
            out SubFrameError error,
            out _));

        Assert.Equal(SubFrameError.None, error);
        Assert.Equal(type, eventType);
        Assert.Equal(1 + payloadLength, consumed);
        Assert.Equal(payloadLength, payload.Length);
        Assert.Equal(count, payload.Span[isMeld ? 2 : 1]);
    }

    [Theory]
    [InlineData(0x03, SubFrameProfile.Live)]
    [InlineData(0x03, SubFrameProfile.Replay)]
    [InlineData(0x04, SubFrameProfile.Live)]
    public void DeferredHand_ConsumesTypeSeatAndCount(byte typeValue, SubFrameProfile profile)
    {
        const byte seat = 1;
        const byte count = 13;

        // 窗口只给 3 字节（类型 + seat + count），后面再摆 2 字节哨兵确认没被吞进牌 id。
        byte[] buffer = [typeValue, seat, count, 0xFF, 0xFF];

        Assert.True(StreamSubFrameReader.TryRead(
            buffer,
            0,
            3,
            profile,
            VisibilityPolicy.ForSeat(0),
            out int consumed,
            out byte eventType,
            out ReadOnlyMemory<byte> payload,
            out SubFrameError error,
            out int requiredBytes));

        Assert.Equal(SubFrameError.None, error);
        Assert.Equal(0, requiredBytes);
        Assert.Equal(typeValue, eventType);
        Assert.Equal(3, consumed); // 类型 1B + 降级 payload 2B；count 不参与长度。
        Assert.Equal(2, payload.Length);
        Assert.Equal(seat, payload.Span[0]);
        Assert.Equal(count, payload.Span[1]);
    }

    [Fact]
    public void VisibilityPolicy_ChoosesFullOrDeferredHandLength()
    {
        const byte seat = 1;
        const byte count = 13;
        const int fullLength = 2 + (count * 2);
        byte[] deal = HandBytes(StreamEventKind.Deal, seat, count);
        byte[] handSync = HandBytes(StreamEventKind.HandSync, seat, count);

        // 本座视角：本座全量，他家 2 字节；观战全 2 字节；全景全量。
        AssertHandLength(deal, VisibilityPolicy.ForSeat(seat), fullLength);
        AssertHandLength(deal, VisibilityPolicy.ForSeat(0), 2);
        AssertHandLength(deal, VisibilityPolicy.ForSpectator(), 2);
        AssertHandLength(deal, VisibilityPolicy.ForPanorama(), fullLength);

        // HandSync 与 Deal 共用同一判据，只在实时档出现。
        AssertHandLength(handSync, VisibilityPolicy.ForSeat(seat), fullLength);
        AssertHandLength(handSync, VisibilityPolicy.ForSeat(0), 2);
        AssertHandLength(handSync, VisibilityPolicy.ForSpectator(), 2);
        AssertHandLength(handSync, VisibilityPolicy.ForPanorama(), fullLength);
    }

    [Fact]
    public void RevealAndHandCount_IgnoreVisibilityPolicy()
    {
        const byte seat = 1;
        const byte count = 13;
        byte[] reveal = HandBytes(StreamEventKind.Reveal, seat, count);
        byte[] handCount = [(byte)StreamEventKind.HandCount, seat, count];

        foreach (VisibilityPolicy policy in new[]
                 {
                     VisibilityPolicy.ForSeat(0),
                     VisibilityPolicy.ForSeat(seat),
                     VisibilityPolicy.ForSpectator(),
                     VisibilityPolicy.ForPanorama(),
                 })
        {
            AssertHandLength(reveal, policy, 2 + (count * 2));
            AssertHandLength(handCount, policy, 2);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void RequestClosed_AnswerLengthZeroOrFive(int answerLength)
    {
        int payloadLength = 11 + answerLength;
        byte[] buffer = new byte[1 + payloadLength];
        buffer[0] = (byte)StreamEventKind.RequestClosed;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(1), 1234L);
        buffer[1 + 8] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(1 + 9, 2), (ushort)answerLength);

        Assert.True(StreamSubFrameReader.TryRead(
            buffer,
            0,
            buffer.Length,
            SubFrameProfile.Live,
            VisibilityPolicy.ForPanorama(),
            out int consumed,
            out byte eventType,
            out ReadOnlyMemory<byte> payload,
            out SubFrameError error,
            out _));

        Assert.Equal(SubFrameError.None, error);
        Assert.Equal((byte)StreamEventKind.RequestClosed, eventType);
        Assert.Equal(1 + payloadLength, consumed);
        Assert.Equal(payloadLength, payload.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(255)]
    public void GameEnded_LengthIsTwentyOnePlusReplayIdLength(int replayIdLength)
    {
        int payloadLength = 21 + replayIdLength;
        byte[] buffer = new byte[1 + payloadLength];
        buffer[0] = (byte)StreamEventKind.GameEnded;
        buffer[1 + 20] = (byte)replayIdLength;

        Assert.True(StreamSubFrameReader.TryRead(
            buffer,
            0,
            buffer.Length,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out int consumed,
            out byte eventType,
            out ReadOnlyMemory<byte> payload,
            out SubFrameError error,
            out _));

        Assert.Equal(SubFrameError.None, error);
        Assert.Equal((byte)StreamEventKind.GameEnded, eventType);
        Assert.Equal(1 + payloadLength, consumed);
        Assert.Equal(payloadLength, payload.Length);
    }

    [Theory]
    [InlineData(0x18, 1, 21)]
    [InlineData(0x03, 1, 2)]
    [InlineData(0x14, 2, 3)]
    [InlineData(0x16, 10, 11)]
    [InlineData(0x1B, 1, 2)]
    [InlineData(0x13, 4, 5)]
    public void Truncated_ReportsRequiredPayloadBytes(int typeValue, int providedBodyBytes, int expectedRequired)
    {
        byte type = (byte)typeValue;
        byte[] buffer = new byte[1 + providedBodyBytes];
        buffer[0] = type;

        Assert.False(StreamSubFrameReader.TryRead(
            buffer,
            0,
            buffer.Length,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out int consumed,
            out byte eventType,
            out ReadOnlyMemory<byte> payload,
            out SubFrameError error,
            out int requiredBytes));

        Assert.Equal(SubFrameError.Truncated, error);
        Assert.Equal(expectedRequired, requiredBytes);
        Assert.Equal(type, eventType);
        Assert.Equal(0, consumed);
        Assert.True(payload.IsEmpty);

        // 连类型字节都没有的零宽窗口：需 1 字节，事件类型不可知。
        Assert.False(StreamSubFrameReader.TryRead(
            buffer,
            0,
            0,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out _,
            out byte emptyWindowType,
            out _,
            out SubFrameError emptyWindowError,
            out int emptyWindowRequired));
        Assert.Equal(SubFrameError.Truncated, emptyWindowError);
        Assert.Equal(1, emptyWindowRequired);
        Assert.Equal(0, emptyWindowType);
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x01)]
    [InlineData(0x02)]
    [InlineData(0x05)]
    [InlineData(0x0F)]
    [InlineData(0x1D)]
    [InlineData(0x20)]
    [InlineData(0xFF)]
    public void UnknownType_IsRejectedInBothProfiles(int typeValue)
    {
        byte type = (byte)typeValue;
        byte[] buffer = new byte[1 + 64];
        buffer[0] = type;

        foreach (SubFrameProfile profile in new[] { SubFrameProfile.Replay, SubFrameProfile.Live })
        {
            Assert.False(StreamSubFrameReader.TryRead(
                buffer,
                0,
                buffer.Length,
                profile,
                VisibilityPolicy.ForPanorama(),
                out int consumed,
                out byte eventType,
                out ReadOnlyMemory<byte> payload,
                out SubFrameError error,
                out int requiredBytes));

            Assert.Equal(SubFrameError.Unsupported, error);
            Assert.Equal(0, requiredBytes);
            Assert.Equal(type, eventType);
            Assert.Equal(0, consumed);
            Assert.True(payload.IsEmpty);
            Assert.False(StreamSubFrameReader.IsSupported(type, profile));
        }
    }

    [Fact]
    public void ProfileFiltering_ReplayRejectsHandSyncAndLiveAcceptsIt()
    {
        byte[] handSync = new byte[1 + 6];
        handSync[0] = (byte)StreamEventKind.HandSync;
        handSync[2] = 0x02;

        Assert.False(StreamSubFrameReader.IsSupported((byte)StreamEventKind.HandSync, SubFrameProfile.Replay));
        Assert.False(StreamSubFrameReader.TryRead(
            handSync,
            0,
            handSync.Length,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out _,
            out byte replayType,
            out _,
            out SubFrameError replayError,
            out _));
        Assert.Equal(SubFrameError.Unsupported, replayError);
        Assert.Equal((byte)StreamEventKind.HandSync, replayType);

        Assert.True(StreamSubFrameReader.TryRead(
            handSync,
            0,
            handSync.Length,
            SubFrameProfile.Live,
            VisibilityPolicy.ForPanorama(),
            out int liveConsumed,
            out byte liveType,
            out ReadOnlyMemory<byte> livePayload,
            out SubFrameError liveError,
            out _));
        Assert.Equal(SubFrameError.None, liveError);
        Assert.Equal((byte)StreamEventKind.HandSync, liveType);
        Assert.Equal(handSync.Length, liveConsumed);
        Assert.Equal(6, livePayload.Length);

        // 两档都接受 0x03 与 0x10–0x1C；缓冲全零即可让各变长种类落到最短长度。
        byte[] buffer = new byte[1 + 512];
        foreach (SubFrameProfile profile in new[] { SubFrameProfile.Replay, SubFrameProfile.Live })
        {
            Assert.True(StreamSubFrameReader.IsSupported((byte)StreamEventKind.Deal, profile));
            for (int typeValue = (byte)StreamEventKind.RoundStarted; typeValue <= (byte)StreamEventKind.HandCount; typeValue++)
            {
                buffer[0] = (byte)typeValue;
                Assert.True(StreamSubFrameReader.IsSupported((byte)typeValue, profile));
                Assert.True(StreamSubFrameReader.TryRead(
                    buffer,
                    0,
                    buffer.Length,
                    profile,
                    VisibilityPolicy.ForPanorama(),
                    out _,
                    out byte eventType,
                    out _,
                    out SubFrameError error,
                    out _));
                Assert.Equal(SubFrameError.None, error);
                Assert.Equal((byte)typeValue, eventType);
            }
        }
    }

    /// <summary>按种类造一条手牌类子帧：类型 1B + seat 1B + count 1B + count×tileId；id 全零不影响长度。</summary>
    private static byte[] HandBytes(StreamEventKind kind, byte seat, byte count)
    {
        byte[] buffer = new byte[1 + 2 + (count * 2)];
        buffer[0] = (byte)kind;
        buffer[1] = seat;
        buffer[2] = count;
        return buffer;
    }

    /// <summary>以实时档读一条手牌类子帧，断言成功且 payload 长度恰为期望值。</summary>
    private static void AssertHandLength(byte[] buffer, VisibilityPolicy policy, int payloadLength)
    {
        Assert.True(StreamSubFrameReader.TryRead(
            buffer,
            0,
            1 + payloadLength,
            SubFrameProfile.Live,
            policy,
            out int consumed,
            out byte eventType,
            out ReadOnlyMemory<byte> payload,
            out SubFrameError error,
            out _));

        Assert.Equal(SubFrameError.None, error);
        Assert.Equal(buffer[0], eventType);
        Assert.Equal(1 + payloadLength, consumed);
        Assert.Equal(payloadLength, payload.Length);
    }
}
