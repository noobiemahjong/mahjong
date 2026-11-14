using System.Buffers.Binary;
using Mahjong.Core.Protocol;
using Mahjong.Session.Stream;
using Xunit;

namespace Mahjong.Tests.Session.Stream;

/// <summary>
/// 批解码契约（T-2c §4 D1）：批头 18 字节（tick i64 / seqBase i64 / count u16，小端），子帧块上限 65517；
/// count = 0 合法；子帧数与 count 不符、尾随字节、子帧截断或类型不合档一律 false。
/// 子帧长度按该流可见性策略判定：手牌类子帧在全景流是全量形态，在座位流/观战流可能是 2 字节降级形态。
/// </summary>
public sealed class BatchFrameReaderTests
{
    [Fact]
    public void GoldenBatch_DecodesHeaderAndSubFrames()
    {
        byte[] roundStarted = [0x03, 0x02, 0x54, 0x00, 0x01];
        byte[] discarded = [0x02, 0x04, 0x00, 0x15, 0x00];
        byte[] seatStateChanged = [0x02, 0x02];
        byte[] payload = BatchPayload(tick: 7, seqBase: 3, (0x10, roundStarted), (0x13, discarded), (0x19, seatStateChanged));

        Assert.True(BatchFrameReader.TryDecode(
            payload,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out BatchFrame frame));

        Assert.Equal(7L, frame.Tick);
        Assert.Equal(3L, frame.SeqBase);
        Assert.Equal(3, frame.Count);
        Assert.Equal((byte)StreamEventKind.RoundStarted, frame.Frames[0].EventType);
        Assert.Equal(roundStarted, frame.Frames[0].Payload.ToArray());
        Assert.Equal((byte)StreamEventKind.Discarded, frame.Frames[1].EventType);
        Assert.Equal(discarded, frame.Frames[1].Payload.ToArray());
        Assert.Equal((byte)StreamEventKind.SeatStateChanged, frame.Frames[2].EventType);
        Assert.Equal(seatStateChanged, frame.Frames[2].Payload.ToArray());

        // 子帧 payload 是入参内存的切片：同一数组、起点 18 + 1 与批内顺序一致。
        Assert.True(frame.Frames[0].Payload.Equals((ReadOnlyMemory<byte>)payload.AsMemory(
            BatchFrameReader.HeaderBytes + 1,
            roundStarted.Length)));
    }

    [Fact]
    public void ZeroCountBatch_IsLegal()
    {
        byte[] payload = BatchPayload(tick: 12, seqBase: 0);

        Assert.True(BatchFrameReader.TryDecode(
            payload,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out BatchFrame frame));

        Assert.Equal(12L, frame.Tick);
        Assert.Equal(0L, frame.SeqBase);
        Assert.Equal(0, frame.Count);
        Assert.Empty(frame.Frames);
    }

    [Fact]
    public void CountAndSubFrameBytesMismatch_ReturnsFalse()
    {
        // count 声明 2 但只跟 1 个子帧。
        byte[] missingChild = BatchPayload(tick: 1, seqBase: 1, (0x1C, [0x00, 0x02]));
        BinaryPrimitives.WriteUInt16LittleEndian(missingChild.AsSpan(16), 2);
        Assert.False(BatchFrameReader.TryDecode(
            missingChild,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out _));

        // count 声明 1 但子帧块为空。
        byte[] noChild = BatchPayload(tick: 1, seqBase: 1);
        BinaryPrimitives.WriteUInt16LittleEndian(noChild.AsSpan(16), 1);
        Assert.False(BatchFrameReader.TryDecode(
            noChild,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out _));

        // 子帧自身截断（HandCount 需 2 字节 payload，只给 1 字节）。
        byte[] truncatedChild = BatchPayload(tick: 1, seqBase: 1, (0x1C, [0x00]));
        Assert.False(BatchFrameReader.TryDecode(
            truncatedChild,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out _));

        // 批头不足 18 字节。
        Assert.False(BatchFrameReader.TryDecode(
            new byte[BatchFrameReader.HeaderBytes - 1],
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out _));
        Assert.False(BatchFrameReader.TryDecode(
            ReadOnlyMemory<byte>.Empty,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out _));
    }

    [Fact]
    public void TrailingBytes_ReturnsFalse()
    {
        byte[] payload = BatchPayload(tick: 2, seqBase: 2, (0x19, [0x02, 0x01]));
        byte[] trailing = new byte[payload.Length + 1];
        payload.CopyTo(trailing, 0);
        Assert.False(BatchFrameReader.TryDecode(
            trailing,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out _));

        // count = 0 的批同样不得有尾随字节。
        byte[] emptyBatch = BatchPayload(tick: 2, seqBase: 0);
        byte[] emptyWithTrailing = new byte[emptyBatch.Length + 1];
        emptyBatch.CopyTo(emptyWithTrailing, 0);
        Assert.False(BatchFrameReader.TryDecode(
            emptyWithTrailing,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForPanorama(),
            out _));
    }

    [Fact]
    public void PayloadLimit_IsMaxSubFrameBlockBytes()
    {
        Assert.Equal(65517, BatchFrameReader.MaxSubFrameBlockBytes);
        Assert.Equal(FrameCodec.MaxPayloadBytes - BatchEncoder.HeaderPayloadBytes, BatchFrameReader.MaxSubFrameBlockBytes);

        // HandCount 子帧恒为 3 字节；65517 / 3 = 21839 个子帧恰好填满子帧块上限。
        const int childBytes = 3;
        int childCount = BatchFrameReader.MaxSubFrameBlockBytes / childBytes;
        Assert.Equal(0, BatchFrameReader.MaxSubFrameBlockBytes % childBytes);
        byte[] maxPayload = new byte[BatchFrameReader.HeaderBytes + BatchFrameReader.MaxSubFrameBlockBytes];
        BinaryPrimitives.WriteInt64LittleEndian(maxPayload, 5);
        BinaryPrimitives.WriteInt64LittleEndian(maxPayload.AsSpan(8), 9);
        BinaryPrimitives.WriteUInt16LittleEndian(maxPayload.AsSpan(16), (ushort)childCount);
        for (int index = 0; index < childCount; index++)
        {
            maxPayload[BatchFrameReader.HeaderBytes + (index * childBytes)] = (byte)StreamEventKind.HandCount;
        }

        Assert.True(BatchFrameReader.TryDecode(
            maxPayload,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForSpectator(),
            out BatchFrame frame));
        Assert.Equal(childCount, frame.Count);

        // 子帧块多 1 字节即越过上限：整段 payload 达 65536，超过 FrameCodec.MaxPayloadBytes。
        byte[] overLimit = new byte[maxPayload.Length + 1];
        maxPayload.CopyTo(overLimit, 0);
        Assert.Equal(FrameCodec.MaxPayloadBytes + 1, overLimit.Length);
        Assert.False(BatchFrameReader.TryDecode(
            overLimit,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForSpectator(),
            out _));
    }

    [Fact]
    public void BatchEncoderRoundTrip_MatchesEncodedBytes()
    {
        byte[] deal = [0x02, 0x02, 0x01, 0x00, 0x02, 0x00];
        byte[] roundStarted = [0x03, 0x02, 0x54, 0x00, 0x01];
        byte[] block = SubFrameBlock((0x03, deal), (0x10, roundStarted));
        byte[] frameBytes = new byte[FrameCodec.HeaderBytes + BatchEncoder.HeaderPayloadBytes + block.Length];
        int written = BatchEncoder.Write(frameBytes, new BatchHeader(21, 4, 2), block);
        Assert.Equal(frameBytes.Length, written);

        Assert.True(FrameCodec.TryReadFrame(frameBytes, out byte frameType, out ReadOnlySpan<byte> framePayload));
        Assert.Equal(FrameTypes.Batch, frameType);
        Assert.True(BatchFrameReader.TryDecode(
            frameBytes.AsMemory(FrameCodec.HeaderBytes, framePayload.Length),
            SubFrameProfile.Live,
            VisibilityPolicy.ForSeat(0x02),
            out BatchFrame frame));

        Assert.Equal(21L, frame.Tick);
        Assert.Equal(4L, frame.SeqBase);
        Assert.Equal(2, frame.Count);
        Assert.Equal((byte)StreamEventKind.Deal, frame.Frames[0].EventType);
        Assert.Equal(deal, frame.Frames[0].Payload.ToArray());
        Assert.Equal((byte)StreamEventKind.RoundStarted, frame.Frames[1].EventType);
        Assert.Equal(roundStarted, frame.Frames[1].Payload.ToArray());

        // 同一批含 0x04 时：实时档可解，回放档整批拒收。
        byte[] blockWithHandSync = SubFrameBlock((0x04, deal), (0x19, [0x02, 0x01]));
        byte[] handSyncBytes = new byte[FrameCodec.HeaderBytes + BatchEncoder.HeaderPayloadBytes + blockWithHandSync.Length];
        BatchEncoder.Write(handSyncBytes, new BatchHeader(22, 6, 2), blockWithHandSync);
        Assert.True(FrameCodec.TryReadFrame(handSyncBytes, out _, out ReadOnlySpan<byte> handSyncPayload));
        ReadOnlyMemory<byte> handSyncFrame = handSyncBytes.AsMemory(FrameCodec.HeaderBytes, handSyncPayload.Length);
        Assert.True(BatchFrameReader.TryDecode(
            handSyncFrame,
            SubFrameProfile.Live,
            VisibilityPolicy.ForSeat(0x02),
            out BatchFrame liveFrame));
        Assert.Equal((byte)StreamEventKind.HandSync, liveFrame.Frames[0].EventType);
        Assert.False(BatchFrameReader.TryDecode(
            handSyncFrame,
            SubFrameProfile.Replay,
            VisibilityPolicy.ForSeat(0x02),
            out _));
    }

    [Fact]
    public void MixedHandBatch_DecodesFullAndDeferredHands()
    {
        const byte count = 13;
        byte[] ownHand = HandPayload(seat: 0, count);
        byte[] payload = BatchPayload(
            tick: 3,
            seqBase: 10,
            (0x03, ownHand),
            (0x03, [0x01, count]),
            (0x03, [0x02, count]),
            (0x03, [0x03, count]));

        Assert.True(BatchFrameReader.TryDecode(
            payload,
            SubFrameProfile.Live,
            VisibilityPolicy.ForSeat(0),
            out BatchFrame frame));

        Assert.Equal(4, frame.Count);
        Assert.Equal((byte)StreamEventKind.Deal, frame.Frames[0].EventType);
        Assert.Equal(2 + (count * 2), frame.Frames[0].Payload.Length);
        Assert.Equal(ownHand, frame.Frames[0].Payload.ToArray());
        for (int index = 1; index < 4; index++)
        {
            Assert.Equal((byte)StreamEventKind.Deal, frame.Frames[index].EventType);
            Assert.Equal(2, frame.Frames[index].Payload.Length);
            Assert.Equal((byte)index, frame.Frames[index].Payload.Span[0]);
            Assert.Equal(count, frame.Frames[index].Payload.Span[1]);
        }
    }

    [Fact]
    public void DeferredHandBatch_LeavesFollowingSubFramesIntact()
    {
        const byte count = 13;
        byte[] reveal = HandPayload(seat: 2, count: 1);
        byte[] payload = BatchPayload(
            tick: 4,
            seqBase: 8,
            (0x03, [0x00, count]),
            (0x1C, [0x00, count]),
            (0x1B, reveal));

        Assert.True(BatchFrameReader.TryDecode(
            payload,
            SubFrameProfile.Live,
            VisibilityPolicy.ForSeat(1),
            out BatchFrame frame));

        Assert.Equal(3, frame.Count);
        Assert.Equal((byte)StreamEventKind.Deal, frame.Frames[0].EventType);
        Assert.Equal(2, frame.Frames[0].Payload.Length);
        Assert.Equal((byte)StreamEventKind.HandCount, frame.Frames[1].EventType);
        Assert.Equal(2, frame.Frames[1].Payload.Length);
        Assert.Equal((byte)StreamEventKind.Reveal, frame.Frames[2].EventType);
        Assert.Equal(reveal, frame.Frames[2].Payload.ToArray());
    }

    [Fact]
    public void SpectatorBatch_HandKindsAreDeferredTwoBytes()
    {
        const byte count = 13;
        byte[] payload = BatchPayload(
            tick: 5,
            seqBase: 0,
            (0x03, [0x00, count]),
            (0x04, [0x01, count]),
            (0x1C, [0x02, count]));

        Assert.True(BatchFrameReader.TryDecode(
            payload,
            SubFrameProfile.Live,
            VisibilityPolicy.ForSpectator(),
            out BatchFrame frame));

        Assert.Equal(3, frame.Count);
        Assert.Equal((byte)StreamEventKind.Deal, frame.Frames[0].EventType);
        Assert.Equal((byte)StreamEventKind.HandSync, frame.Frames[1].EventType);
        Assert.Equal((byte)StreamEventKind.HandCount, frame.Frames[2].EventType);
        for (int index = 0; index < 3; index++)
        {
            Assert.Equal(2, frame.Frames[index].Payload.Length);
            Assert.Equal((byte)index, frame.Frames[index].Payload.Span[0]);
            Assert.Equal(count, frame.Frames[index].Payload.Span[1]);
        }
    }

    [Fact]
    public void PanoramaBatch_HandsUseFullLengthAndHandCountStaysTwoBytes()
    {
        const byte count = 13;
        byte[] first = HandPayload(seat: 1, count);
        byte[] second = HandPayload(seat: 2, count);
        byte[] payload = BatchPayload(
            tick: 6,
            seqBase: 0,
            (0x03, first),
            (0x04, second),
            (0x1C, [0x02, count]));

        Assert.True(BatchFrameReader.TryDecode(
            payload,
            SubFrameProfile.Live,
            VisibilityPolicy.ForPanorama(),
            out BatchFrame frame));

        Assert.Equal(3, frame.Count);
        Assert.Equal(first, frame.Frames[0].Payload.ToArray());
        Assert.Equal(second, frame.Frames[1].Payload.ToArray());
        Assert.Equal(2 + (count * 2), frame.Frames[0].Payload.Length);
        Assert.Equal(2 + (count * 2), frame.Frames[1].Payload.Length);
        Assert.Equal((byte)StreamEventKind.HandCount, frame.Frames[2].EventType);
        Assert.Equal(2, frame.Frames[2].Payload.Length);
    }

    /// <summary>全量手牌形态：seat 1B + count 1B + count 个 tileId（小端 u16）。</summary>
    private static byte[] HandPayload(byte seat, byte count)
    {
        byte[] payload = new byte[2 + (count * 2)];
        payload[0] = seat;
        payload[1] = count;
        for (int index = 0; index < count; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2 + (index * 2), 2), (ushort)(0x0100 + index));
        }

        return payload;
    }

    private static byte[] SubFrameBlock(params (byte Type, byte[] Payload)[] children)
    {
        byte[] block = new byte[children.Sum(child => 1 + child.Payload.Length)];
        int offset = 0;
        foreach ((byte type, byte[] payload) in children)
        {
            block[offset++] = type;
            payload.CopyTo(block.AsSpan(offset));
            offset += payload.Length;
        }

        return block;
    }

    private static byte[] BatchPayload(long tick, long seqBase, params (byte Type, byte[] Payload)[] children)
    {
        byte[] block = SubFrameBlock(children);
        byte[] payload = new byte[BatchFrameReader.HeaderBytes + block.Length];
        BinaryPrimitives.WriteInt64LittleEndian(payload, tick);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(8), seqBase);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(16), (ushort)children.Length);
        block.CopyTo(payload.AsSpan(BatchFrameReader.HeaderBytes));
        return payload;
    }
}
