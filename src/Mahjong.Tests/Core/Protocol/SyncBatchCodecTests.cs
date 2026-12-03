using System.Buffers.Binary;
using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Xunit;

namespace Mahjong.Tests.Core.Protocol;

/// <summary>
/// C1/C2：<c>SyncBatch</c>（四类原语，<c>ActionAnswer</c> 无 <c>tileId</c>）与新 <c>Command(DecisionId)</c>
/// 紧凑二进制往返无损；坏帧、截断、尾随字节与非法字段严格返回 <c>false</c>；<see cref="ProtocolVersion.Value"/> 已递增。
/// </summary>
public sealed class SyncBatchCodecTests
{
    [Fact]
    public void ProtocolVersion_IsIncrementedToTwo()
    {
        Assert.Equal((ushort)2, ProtocolVersion.Value);
        Assert.True(FrameTypes.IsKnown(FrameTypes.SyncBatch));
    }

    [Fact]
    public void Command_RoundTripsDecisionIdAndFieldsIn21Bytes()
    {
        CommandMessage original = new(DecisionId: 42, ClientSeq: 99, Verb: (byte)CommandVerb.Kong, Slot: 7, CardId: 136);
        byte[] frame = new byte[FrameCodec.HeaderBytes + 21];

        int written = FrameCodec.WriteCommand(frame, in original);
        Assert.Equal(26, written);

        Assert.True(FrameCodec.TryReadFrame(frame, out byte type, out ReadOnlySpan<byte> payload));
        Assert.Equal(FrameTypes.Command, type);
        Assert.Equal(21, payload.Length);
        Assert.True(FrameCodec.TryParseCommand(payload, out CommandMessage decoded));
        Assert.Equal(original, decoded);
    }

    [Fact]
    public void SyncBatch_AllInStreamRecordKinds_RoundTripLosslessly()
    {
        SyncBatchRecord[] records =
        [
            SyncBatchRecord.ForSyncValue(tag: 1, value: 2, authorityTick: 10),
            SyncBatchRecord.ForCardReveal(ZoneKind.Hand, seat: 1, slot: 13, tileId: 136, reason: 2),
            SyncBatchRecord.ForActionAnswer(decisionId: 77, seat: 1, verb: CommandVerb.Discard, slot: 5, authorityTick: 15),
            SyncBatchRecord.ForSeatControl(SyncSeatControlKinds.SeatState, seat: 3, value: 2),
        ];

        SyncBatchHeader header = new(Tick: 15, SeqBase: 1, Count: (ushort)records.Length);
        byte[] frame = new byte[SyncBatchCodec.GetFrameSize(records)];
        int written = SyncBatchCodec.WriteFrame(frame, in header, records);
        Assert.Equal(frame.Length, written);

        // 字节布局校验：5B 帧头 + 18B 批头 + (1+17) + (1+7) + (1+20) + (1+3) = 74B；ActionAnswer 精确 20B（无 tileId）。
        Assert.Equal(5 + 18 + 18 + 8 + 21 + 4, written);

        Assert.True(SyncBatchCodec.TryReadFrame(frame, out SyncBatchHeader decodedHeader, out SyncBatchRecord[] decoded));
        Assert.Equal(header, decodedHeader);
        Assert.Equal(records, decoded);
    }

    [Fact]
    public void SyncBatch_OutOfBandUiAttachMode_RoundTripsWithSeqBaseZero()
    {
        SyncBatchRecord[] detached = [SyncBatchRecord.ForSeatControl(SyncSeatControlKinds.UiAttachMode, seat: 2, value: 0)];
        SyncBatchRecord[] attached = [SyncBatchRecord.ForSeatControl(SyncSeatControlKinds.UiAttachMode, seat: ZoneId.PublicSeat, value: 1)];

        byte[] buf1 = new byte[SyncBatchCodec.GetFrameSize(detached)];
        int len1 = SyncBatchCodec.WriteFrame(buf1, new SyncBatchHeader(Tick: 8, SeqBase: 0, Count: 1), detached);
        Assert.True(SyncBatchCodec.TryReadFrame(buf1.AsSpan(0, len1), out SyncBatchHeader h1, out SyncBatchRecord[] r1));
        Assert.Equal(0, h1.SeqBase);
        Assert.Equal(detached, r1);

        byte[] buf2 = new byte[SyncBatchCodec.GetFrameSize(attached)];
        int len2 = SyncBatchCodec.WriteFrame(buf2, new SyncBatchHeader(Tick: 9, SeqBase: 0, Count: 1), attached);
        Assert.True(SyncBatchCodec.TryReadFrame(buf2.AsSpan(0, len2), out SyncBatchHeader h2, out SyncBatchRecord[] r2));
        Assert.Equal(0, h2.SeqBase);
        Assert.Equal(attached, r2);
    }

    [Fact]
    public void SyncBatch_RejectsTruncatedAndTrailingPayloads()
    {
        SyncBatchRecord[] records =
        [
            SyncBatchRecord.ForActionAnswer(decisionId: 1, seat: 0, verb: CommandVerb.Pass, slot: 0, authorityTick: 3),
        ];
        byte[] payload = new byte[SyncBatchCodec.GetPayloadSize(records)];
        int written = SyncBatchCodec.WritePayload(payload, new SyncBatchHeader(3, 1, 1), records);
        Assert.Equal(payload.Length, written);

        for (int len = 0; len < payload.Length; len++)
        {
            Assert.False(SyncBatchCodec.TryReadPayload(payload.AsSpan(0, len), out _, out _));
        }

        byte[] trailing = [.. payload, 0x00];
        Assert.False(SyncBatchCodec.TryReadPayload(trailing, out _, out _));
    }

    [Fact]
    public void SyncBatch_RejectsInvalidHeaderAndRecordFields()
    {
        // 1. count = 0
        byte[] zeroCount = new byte[SyncBatchCodec.HeaderPayloadBytes];
        Assert.False(SyncBatchCodec.TryReadPayload(zeroCount, out _, out _));

        // 2. 负 tick / 负 seqBase
        byte[] validPayload = EncodeSingle(
            new SyncBatchHeader(5, 1, 1),
            SyncBatchRecord.ForSeatControl(SyncSeatControlKinds.SeatState, 0, 0));

        byte[] negTick = (byte[])validPayload.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(negTick, -1);
        Assert.False(SyncBatchCodec.TryReadPayload(negTick, out _, out _));

        byte[] negSeq = (byte[])validPayload.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(negSeq.AsSpan(8), -1);
        Assert.False(SyncBatchCodec.TryReadPayload(negSeq, out _, out _));

        // 3. 未知原语 kind
        byte[] badKind = (byte[])validPayload.Clone();
        badKind[SyncBatchCodec.HeaderPayloadBytes] = 99;
        Assert.False(SyncBatchCodec.TryReadPayload(badKind, out _, out _));

        // 4. CardReveal 非法 ZoneKind.Wall(0) / tileId=0 / tileId=137 / reason=0 / seat=4
        byte[] revealPayload = EncodeSingle(
            new SyncBatchHeader(5, 1, 1),
            SyncBatchRecord.ForCardReveal(ZoneKind.Hand, 0, 0, 1, 1));

        byte[] wallReveal = (byte[])revealPayload.Clone();
        wallReveal[SyncBatchCodec.HeaderPayloadBytes + 1] = (byte)ZoneKind.Wall;
        Assert.False(SyncBatchCodec.TryReadPayload(wallReveal, out _, out _));

        byte[] badSeatReveal = (byte[])revealPayload.Clone();
        badSeatReveal[SyncBatchCodec.HeaderPayloadBytes + 2] = 4;
        Assert.False(SyncBatchCodec.TryReadPayload(badSeatReveal, out _, out _));

        byte[] zeroTileReveal = (byte[])revealPayload.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(zeroTileReveal.AsSpan(SyncBatchCodec.HeaderPayloadBytes + 5), 0);
        Assert.False(SyncBatchCodec.TryReadPayload(zeroTileReveal, out _, out _));

        byte[] overTileReveal = (byte[])revealPayload.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(overTileReveal.AsSpan(SyncBatchCodec.HeaderPayloadBytes + 5), 137);
        Assert.False(SyncBatchCodec.TryReadPayload(overTileReveal, out _, out _));

        byte[] badReasonReveal = (byte[])revealPayload.Clone();
        badReasonReveal[SyncBatchCodec.HeaderPayloadBytes + 7] = 0;
        Assert.False(SyncBatchCodec.TryReadPayload(badReasonReveal, out _, out _));

        // 5. ActionAnswer 非法 decisionId=0 / verb=6 / seat=9
        byte[] answerPayload = EncodeSingle(
            new SyncBatchHeader(5, 1, 1),
            SyncBatchRecord.ForActionAnswer(1, 0, CommandVerb.Discard, 0, 5));

        byte[] zeroDecision = (byte[])answerPayload.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(zeroDecision.AsSpan(SyncBatchCodec.HeaderPayloadBytes + 1), 0);
        Assert.False(SyncBatchCodec.TryReadPayload(zeroDecision, out _, out _));

        byte[] badVerb = (byte[])answerPayload.Clone();
        badVerb[SyncBatchCodec.HeaderPayloadBytes + 10] = 6;
        Assert.False(SyncBatchCodec.TryReadPayload(badVerb, out _, out _));

        // 6. seqBase == 0 混入非 UiAttachMode 记录，或 seqBase > 0 混入 UiAttachMode 记录
        byte[] inStreamWithZeroSeq = (byte[])validPayload.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(inStreamWithZeroSeq.AsSpan(8), 0);
        Assert.False(SyncBatchCodec.TryReadPayload(inStreamWithZeroSeq, out _, out _));

        byte[] uiAttachWithNonZeroSeq = EncodeSingle(
            new SyncBatchHeader(5, 0, 1),
            SyncBatchRecord.ForSeatControl(SyncSeatControlKinds.UiAttachMode, 0, 0));
        BinaryPrimitives.WriteInt64LittleEndian(uiAttachWithNonZeroSeq.AsSpan(8), 1);
        Assert.False(SyncBatchCodec.TryReadPayload(uiAttachWithNonZeroSeq, out _, out _));
    }

    private static byte[] EncodeSingle(SyncBatchHeader header, SyncBatchRecord record)
    {
        SyncBatchRecord[] records = [record];
        byte[] payload = new byte[SyncBatchCodec.GetPayloadSize(records)];
        SyncBatchCodec.WritePayload(payload, in header, records);
        return payload;
    }
}
