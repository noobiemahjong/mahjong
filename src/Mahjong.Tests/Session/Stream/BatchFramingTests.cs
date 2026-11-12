using Mahjong.Session.Stream;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Stream;

/// <summary>
/// 批封包契约：<c>frameCount u16 小端 + (type u8 + payload)[]</c>，子帧按 seq 升序、无对齐；
/// frameCount 恒等于子帧数；Batch 只作封包标记，永不作为帧种类出现。
/// 期望字节逐字节手写。
/// </summary>
public sealed class BatchFramingTests
{
    [Fact]
    public void SameTickFrames_EncodeCountThenTypeAndPayload()
    {
        var source = new FakeStreamSource();
        AppendAt(source, StreamEventKind.RoundStarted, tick: 5);
        AppendAt(source, StreamEventKind.Discarded, tick: 5);
        AppendAt(source, StreamEventKind.SeatStateChanged, tick: 5);
        var factory = new SessionStreamFactory(source);

        IReadOnlyList<StreamFrame> frames = factory.ForPanorama().GetFramesFrom(1);
        byte[] batch = BatchFramer.Encode(frames);

        // C5：3 帧 → 03 00 | 10 + 5B | 13 + 5B | 19 + 2B，共 17B。
        Assert.Equal(
            new byte[]
            {
                0x03, 0x00,
                0x10, 0x03, 0x02, 0x54, 0x00, 0x01,
                0x13, 0x02, 0x04, 0x00, 0x15, 0x00,
                0x19, 0x02, 0x02,
            },
            batch);
        Assert.Equal(BatchFramer.HeaderSize + 1 + 5 + 1 + 5 + 1 + 2, batch.Length);
        Assert.Equal((ushort)3, BitConverter.ToUInt16(batch, 0));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void FrameCount_EqualsChildCount(int childCount)
    {
        var source = new FakeStreamSource();
        for (int index = 0; index < childCount; index++)
        {
            AppendAt(source, StreamEventKind.Discarded, tick: 9);
        }

        IReadOnlyList<StreamFrame> frames = new SessionStreamFactory(source).ForPanorama().GetFramesFrom(1);
        byte[] batch = BatchFramer.Encode(frames);

        // C5：帧数小端写在前两字节；总长 = 2 + Σ(1 + payload)。
        int expectedLength = BatchFramer.HeaderSize + frames.Sum(frame => 1 + frame.Payload.Length);
        Assert.Equal((ushort)childCount, BitConverter.ToUInt16(batch, 0));
        Assert.Equal(expectedLength, batch.Length);

        int offset = BatchFramer.HeaderSize;
        for (int index = 0; index < frames.Count; index++)
        {
            Assert.Equal((byte)frames[index].Kind, batch[offset]);
            byte[] child = frames[index].Payload.ToArray();
            Assert.Equal(child, batch[(offset + 1)..(offset + 1 + child.Length)]);
            offset += 1 + child.Length;
        }

        Assert.Equal(batch.Length, offset);
    }

    [Fact]
    public void Batch_IsNeverAFrameKind()
    {
        var source = new FakeStreamSource();
        StreamTestData.AppendAllKinds(source);
        ISessionStreamFactory factory = new SessionStreamFactory(source);

        // C5/C11：Batch 只作封包标记（0x01），六条流无一是 Batch；请求帧只投目标座 2 与全景，故其余流少一帧。
        Assert.Equal(0x01, (byte)StreamEventKind.Batch);
        for (byte seat = 0; seat < 4; seat++)
        {
            AssertNoBatchFrames(factory.ForSeat(seat), seat == StreamTestData.DefaultSeat ? 13 : 12);
        }

        AssertNoBatchFrames(factory.ForSpectator(), 12);
        AssertNoBatchFrames(factory.ForPanorama(), 13);
    }

    [Fact]
    public void EmptyBatch_IsRejected()
    {
        // C5：空批没有 frameCount 的合法值，直接拒绝。
        Assert.Throws<ArgumentException>(() => BatchFramer.Encode([]));
    }

    [Fact]
    public void CrossTickBatch_IsRejected()
    {
        StreamFrame[] frames =
        [
            new(1, 5, StreamEventKind.Discarded, new byte[] { 0x00, 0x00, 0x00, 0x15, 0x00 }),
            new(2, 6, StreamEventKind.Discarded, new byte[] { 0x00, 0x01, 0x00, 0x16, 0x00 }),
        ];

        // C5：一批只能有一个 tick；跨 tick 抛 ArgumentException 而不是静默合并。
        Assert.Throws<ArgumentException>(() => BatchFramer.Encode(frames));
    }

    [Fact]
    public void BatchKindChild_IsRejected()
    {
        StreamFrame[] frames =
        [
            new(1, 5, StreamEventKind.Discarded, new byte[] { 0x00, 0x00, 0x00, 0x15, 0x00 }),
            new(2, 5, StreamEventKind.Batch, new byte[] { 0x01, 0x02 }),
        ];

        // C5：Batch 不得成为子帧种类，否则批次可无限嵌套。
        Assert.Throws<ArgumentException>(() => BatchFramer.Encode(frames));
    }

    [Fact]
    public void TooManyChildFrames_IsRejected()
    {
        StreamFrame[] frames = new StreamFrame[ushort.MaxValue + 1];
        Array.Fill(frames, new StreamFrame(1, 5, StreamEventKind.SeatStateChanged, new byte[] { 0x00, 0x02 }));

        // C5：frameCount 只有 u16，65536 帧不可编码。
        Assert.Throws<ArgumentException>(() => BatchFramer.Encode(frames));
    }

    [Fact]
    public void TwoBatches_KeepTheirOwnChildren()
    {
        var source = new FakeStreamSource();
        AppendAt(source, StreamEventKind.RoundStarted, tick: 5);
        AppendAt(source, StreamEventKind.SeatStateChanged, tick: 6);
        var factory = new SessionStreamFactory(source);

        IReadOnlyList<StreamFrame> frames = factory.ForPanorama().GetFramesFrom(1);
        byte[] first = BatchFramer.Encode([frames[0]]);
        byte[] second = BatchFramer.Encode([frames[1]]);

        // C5：批只复刻自己的子帧，不带上别 tick 的载荷。
        Assert.Equal(new byte[] { 0x01, 0x00, 0x10, 0x03, 0x02, 0x54, 0x00, 0x01 }, first);
        Assert.Equal(new byte[] { 0x01, 0x00, 0x19, 0x02, 0x02 }, second);
        Assert.Equal((ushort)1, BitConverter.ToUInt16(first, 0));
        Assert.Equal((ushort)1, BitConverter.ToUInt16(second, 0));
    }

    private static void AppendAt(FakeStreamSource source, StreamEventKind kind, long tick)
    {
        StreamSourceEvent sourceEvent = StreamTestData.Create(kind);
        sourceEvent.Tick = tick;
        source.Append(sourceEvent);
    }

    private static void AssertNoBatchFrames(ISessionStream stream, int expectedCount)
    {
        IReadOnlyList<StreamFrame> frames = stream.GetFramesFrom(1);
        Assert.Equal(expectedCount, frames.Count);
        Assert.All(frames, frame => Assert.NotEqual(StreamEventKind.Batch, frame.Kind));
    }
}
