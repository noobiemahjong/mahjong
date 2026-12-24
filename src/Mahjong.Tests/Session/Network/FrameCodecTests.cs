using System.Buffers.Binary;
using Mahjong.Core.Protocol;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// 帧与握手编解码：帧外壳 <c>[u32 length][u8 type][payload]</c> 的往返、长度规则、64KB 边界与短读 false，
/// Command/Ack/Ping 的定长解析，Hello/Resume 的字段序，Welcome/Reject/Batch/Sync/Pong 的写出布局。
/// 期望值按 protocol §1–§4 的偏移表逐个字节手算（金标数组），不用被测编码器的输出当期望。
/// </summary>
public sealed class FrameCodecTests
{
    /// <summary>Command 的 21 字节 payload 金标：requestId 0x0102030405060708、clientSeq 0x1112131415161718、verb 4、slot 0x0201、cardId 0x0403。</summary>
    private static readonly byte[] CommandPayloadGolden =
    [
        0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01,
        0x18, 0x17, 0x16, 0x15, 0x14, 0x13, 0x12, 0x11,
        0x04,
        0x01, 0x02,
        0x03, 0x04,
    ];

    /// <summary>Command 整帧金标：length 22 = 1 + 21、type 0x10。</summary>
    private static readonly byte[] CommandFrameGolden =
    [
        0x16, 0x00, 0x00, 0x00,
        0x10,
        .. CommandPayloadGolden,
    ];

    /// <summary>Sync 整帧金标：length 3 = 1 + 2（kind 0 + seat 3）、type 0x21。</summary>
    private static readonly byte[] SyncFrameGolden = [0x03, 0x00, 0x00, 0x00, 0x21, 0x00, 0x03];

    /// <summary>Batch 整帧金标：length 23 = 1 + 18（批头）+ 4（两个 2 字节子帧）、type 0x20。</summary>
    private static readonly byte[] BatchFrameGolden =
    [
        0x17, 0x00, 0x00, 0x00,
        0x20,
        0x05, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x0A, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x02, 0x00,
        0x10, 0xAA, 0x11, 0xBB,
    ];

    /// <summary>Pong 整帧金标：length 1、type 0x41、无 payload。</summary>
    private static readonly byte[] PongFrameGolden = [0x01, 0x00, 0x00, 0x00, 0x41];

    /// <summary>Reject 整帧金标：length 2、type 0x03、reason 3（room full）。</summary>
    private static readonly byte[] RejectFrameGolden = [0x02, 0x00, 0x00, 0x00, 0x03, 0x03];

    /// <summary>Hello 的 contentHash 金标：0x01…0x20。</summary>
    private static readonly byte[] ContentHashGolden =
    [
        0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08,
        0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x10,
        0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18,
        0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x20,
    ];

    /// <summary>
    /// Hello 的 84 字节 payload 金标：版本 1/2、contentHash 32B、playerToken 全 0、role 0、
    /// roomCode "AB12CD"、password 空、name "P1"、avatarId 7、voiceGender 0。
    /// </summary>
    private static readonly byte[] HelloGolden =
    [
        0x01, 0x00,
        0x02, 0x00,
        .. ContentHashGolden,
        .. new byte[32],
        0x00,
        0x06, (byte)'A', (byte)'B', (byte)'1', (byte)'2', (byte)'C', (byte)'D',
        0x00,
        0x02, 0x00, (byte)'P', (byte)'1',
        0x07, 0x00,
        0x00,
    ];

    /// <summary>Resume 的 token 金标：32 × 0xAB。</summary>
    private static readonly byte[] ResumeTokenGolden = Enumerable.Repeat((byte)0xAB, 32).ToArray();

    /// <summary>Resume 的 40 字节 payload 金标：token 32B + lastAckSeq 0x0102030405060708。</summary>
    private static readonly byte[] ResumeGolden =
    [
        .. ResumeTokenGolden,
        0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01,
    ];

    /// <summary>Welcome 的 token 金标：32 × 0x5A。</summary>
    private static readonly byte[] WelcomeTokenGolden = Enumerable.Repeat((byte)0x5A, 32).ToArray();

    /// <summary>
    /// Welcome 整帧金标：length 72 = 1 + 71、type 0x02、selfSeat 2、token 32B、roomCode "AB12CD"、tickRate 10、
    /// 两条 settings（rules=2、roomCode=AB12CD）。
    /// </summary>
    private static readonly byte[] WelcomeFrameGolden =
    [
        0x48, 0x00, 0x00, 0x00,
        0x02,
        0x02,
        .. WelcomeTokenGolden,
        0x06, (byte)'A', (byte)'B', (byte)'1', (byte)'2', (byte)'C', (byte)'D',
        0x0A,
        0x02, 0x00,
        0x05, 0x00, (byte)'r', (byte)'u', (byte)'l', (byte)'e', (byte)'s',
        0x01, 0x00, (byte)'2',
        0x08, 0x00, (byte)'r', (byte)'o', (byte)'o', (byte)'m', (byte)'C', (byte)'o', (byte)'d', (byte)'e',
        0x06, 0x00, (byte)'A', (byte)'B', (byte)'1', (byte)'2', (byte)'C', (byte)'D',
    ];

    /// <summary>十类帧的 type 码，来自 protocol §1 表，顺序与表一致。</summary>
    private static readonly byte[] KnownFrameTypes =
    [
        FrameTypes.Hello,
        FrameTypes.Welcome,
        FrameTypes.Reject,
        FrameTypes.Command,
        FrameTypes.Batch,
        FrameTypes.Sync,
        FrameTypes.Ack,
        FrameTypes.Resume,
        FrameTypes.Ping,
        FrameTypes.Pong,
    ];

    [Fact]
    public void TryReadFrame_ParsesGoldenCommandFrame()
    {
        Assert.Equal(26, CommandFrameGolden.Length);

        Assert.True(FrameCodec.TryReadFrame(CommandFrameGolden, out byte type, out ReadOnlySpan<byte> payload));
        Assert.Equal(FrameTypes.Command, type);
        Assert.Equal(CommandPayloadGolden, payload.ToArray());

        // 长度字段 = 1 + payload：0x16 = 22 = 1 + 21。
        Assert.Equal(22u, BinaryPrimitives.ReadUInt32LittleEndian(CommandFrameGolden));
        Assert.Equal(CommandPayloadGolden.Length, (int)BinaryPrimitives.ReadUInt32LittleEndian(CommandFrameGolden) - 1);

        Assert.True(FrameCodec.TryParseCommand(payload, out CommandMessage command));
        Assert.Equal(0x0102030405060708L, command.DecisionId);
        Assert.Equal(0x1112131415161718L, command.ClientSeq);
        Assert.Equal((byte)0x04, command.Verb);
        Assert.Equal((ushort)0x0201, command.Slot);
        Assert.Equal((ushort)0x0403, command.CardId);

        // 客户端写侧与读侧互逆：同一金标 payload 写回整帧逐字节一致。
        byte[] commandBuffer = new byte[CommandFrameGolden.Length];
        int commandWritten = FrameCodec.WriteCommand(commandBuffer, command);
        Assert.Equal(CommandFrameGolden.Length, commandWritten);
        Assert.Equal(CommandFrameGolden, commandBuffer);

        ArgumentException shortCommand = Assert.Throws<ArgumentException>(() =>
        {
            _ = FrameCodec.WriteCommand(new byte[commandWritten - 1], command);
        });
        Assert.Equal("destination", shortCommand.ParamName);
    }

    [Fact]
    public void WriteFrame_ProducesGoldenBytesAndRoundTripsEveryKnownType()
    {
        byte[] buffer = new byte[16];
        int written = FrameCodec.WriteFrame(buffer, FrameTypes.Sync, [0x00, 0x03]);

        Assert.Equal(7, written);
        Assert.Equal(SyncFrameGolden, buffer[..written]);

        Assert.True(FrameCodec.TryReadFrame(buffer.AsSpan(0, written), out byte type, out ReadOnlySpan<byte> payload));
        Assert.Equal(FrameTypes.Sync, type);
        Assert.Equal(new byte[] { 0x00, 0x03 }, payload.ToArray());

        // 十类帧同一路径往返：type 与 payload 原样还原。
        byte[] roundTripPayload = [0x00, 0x7F, 0xFF];
        foreach (byte frameType in KnownFrameTypes)
        {
            int frameLength = FrameCodec.WriteFrame(buffer, frameType, roundTripPayload);
            Assert.Equal(FrameCodec.HeaderBytes + roundTripPayload.Length, frameLength);

            Assert.True(FrameCodec.TryReadFrame(buffer.AsSpan(0, frameLength), out byte readType, out ReadOnlySpan<byte> readPayload));
            Assert.Equal(frameType, readType);
            Assert.Equal(roundTripPayload, readPayload.ToArray());
        }
    }

    [Fact]
    public void TryReadFrame_ReturnsFalseOnShortReadAndLengthMismatch()
    {
        byte[] pingFrame = [0x01, 0x00, 0x00, 0x00, 0x40];

        // 正对照：length 1、type 0x40，payload 为空。
        Assert.True(FrameCodec.TryReadFrame(pingFrame, out byte pingType, out ReadOnlySpan<byte> pingPayload));
        Assert.Equal(FrameTypes.Ping, pingType);
        Assert.True(pingPayload.IsEmpty);

        Assert.False(FrameCodec.TryReadFrame(ReadOnlySpan<byte>.Empty, out _, out _));
        Assert.False(FrameCodec.TryReadFrame(pingFrame.AsSpan(0, 4), out _, out _));

        // 声明 length 2，实际只有 1 字节 payload：短读。
        Assert.False(FrameCodec.TryReadFrame([0x02, 0x00, 0x00, 0x00, 0x40], out _, out _));

        // length 0 与「声明值小于实际长度」都不是合法帧。
        Assert.False(FrameCodec.TryReadFrame([0x00, 0x00, 0x00, 0x00, 0x40], out _, out _));
        Assert.False(FrameCodec.TryReadFrame([0x01, 0x00, 0x00, 0x00, 0x40, 0x00], out _, out _));

        // 声明 6、实际 5：同一帧的截断副本。
        Assert.False(FrameCodec.TryReadFrame([0x06, 0x00, 0x00, 0x00, 0x10], out _, out _));
    }

    [Fact]
    public void TryReadFrame_Enforces64KByteBoundary()
    {
        // 恰好 64KB：length 65536 = 1 + 65535 payload。
        byte[] payload = new byte[FrameCodec.MaxPayloadBytes];
        byte[] frame = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes];

        int written = FrameCodec.WriteFrame(frame, FrameTypes.Batch, payload);

        Assert.Equal(65540, written);
        Assert.Equal((uint)FrameCodec.MaxFrameBytes, BinaryPrimitives.ReadUInt32LittleEndian(frame));
        Assert.True(FrameCodec.TryReadFrame(frame, out byte type, out ReadOnlySpan<byte> readPayload));
        Assert.Equal(FrameTypes.Batch, type);
        Assert.Equal(FrameCodec.MaxPayloadBytes, readPayload.Length);

        // length 65537 超上限：即使缓冲区长度与声明一致也拒绝。
        byte[] overLimit = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(overLimit, (uint)(FrameCodec.MaxFrameBytes + 1));
        overLimit[FrameCodec.LengthPrefixBytes] = FrameTypes.Batch;
        Assert.False(FrameCodec.TryReadFrame(overLimit, out _, out _));

        // 0xFFFFFFFF 同样按越界拒绝，不按有符号数回绕。
        byte[] absurd = [0xFF, 0xFF, 0xFF, 0xFF, 0x40];
        Assert.False(FrameCodec.TryReadFrame(absurd, out _, out _));

        // 写侧：payload 65536 已超 64KB 帧上限（length 需 65537）。
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = FrameCodec.WriteFrame(
                new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes + 1],
                FrameTypes.Batch,
                new byte[FrameCodec.MaxPayloadBytes + 1]);
        });
    }

    [Fact]
    public void TryReadFrame_RejectsUnknownTypeAndZeroLength()
    {
        Assert.Equal(10, KnownFrameTypes.Length);
        Assert.Equal(10, KnownFrameTypes.Distinct().Count());

        foreach (byte frameType in KnownFrameTypes)
        {
            Assert.True(FrameTypes.IsKnown(frameType));
        }

        // 未知 type：长度合法但不在白名单。
        Assert.False(FrameTypes.IsKnown(0x99));
        Assert.False(FrameTypes.IsKnown(0x00));
        Assert.False(FrameCodec.TryReadFrame([0x01, 0x00, 0x00, 0x00, 0x99], out _, out _));
        Assert.False(FrameCodec.TryReadFrame([0x01, 0x00, 0x00, 0x00, 0x00], out _, out _));

        // 0x1B/0x1C 是 Batch 子帧的 eventType，不是帧 type。
        Assert.False(FrameTypes.IsKnown(0x1B));
        Assert.False(FrameTypes.IsKnown(0x1C));
        Assert.False(FrameCodec.TryReadFrame([0x01, 0x00, 0x00, 0x00, 0x1B], out _, out _));
    }

    [Fact]
    public void WriteFrame_RejectsUnknownTypeOversizedPayloadAndShortDestination()
    {
        Assert.Throws<ArgumentException>(() =>
        {
            _ = FrameCodec.WriteFrame(new byte[5], FrameTypes.Ping, [0x00]);
        });

        ArgumentException shortBuffer = Assert.Throws<ArgumentException>(() =>
        {
            _ = FrameCodec.WriteFrame(new byte[4], FrameTypes.Ping, [0x00]);
        });
        Assert.Equal("destination", shortBuffer.ParamName);

        // 恰好够长：length 1 + type + 1 字节 payload。
        byte[] exact = new byte[6];
        Assert.Equal(6, FrameCodec.WriteFrame(exact, FrameTypes.Ping, [0x00]));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = FrameCodec.WriteFrame(new byte[16], 0x1B, [0x00]);
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = FrameCodec.WriteFrame(
                new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes + 1],
                FrameTypes.Command,
                new byte[FrameCodec.MaxPayloadBytes + 1]);
        });
    }

    [Fact]
    public void TryParseCommand_RequiresExactLengthAndKeepsSignedValues()
    {
        Assert.True(FrameCodec.TryParseCommand(CommandPayloadGolden, out CommandMessage command));
        Assert.Equal(21, CommandPayloadGolden.Length);
        Assert.Equal(0x0102030405060708L, command.DecisionId);
        Assert.Equal(0x1112131415161718L, command.ClientSeq);
        Assert.Equal((byte)0x04, command.Verb);
        Assert.Equal((ushort)0x0201, command.Slot);
        Assert.Equal((ushort)0x0403, command.CardId);

        // codec 不改写符号：requestId -1、clientSeq -2 原样带出，由宿主按坏帧断开。
        byte[] signedPayload =
        [
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0xFE, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0x07,
            0x02, 0x01,
            0xFF, 0xFF,
        ];
        Assert.True(FrameCodec.TryParseCommand(signedPayload, out CommandMessage signed));
        Assert.Equal(-1L, signed.DecisionId);
        Assert.Equal(-2L, signed.ClientSeq);
        Assert.Equal((byte)7, signed.Verb);
        Assert.Equal((ushort)0x0102, signed.Slot);
        Assert.Equal((ushort)0xFFFF, signed.CardId);

        // 写侧同样不改写符号：负 requestId/clientSeq 原样写回。
        byte[] signedBuffer = new byte[FrameCodec.HeaderBytes + signedPayload.Length];
        Assert.Equal(signedBuffer.Length, FrameCodec.WriteCommand(signedBuffer, signed));
        Assert.Equal(signedPayload, signedBuffer[FrameCodec.HeaderBytes..]);

        Assert.False(FrameCodec.TryParseCommand(CommandPayloadGolden.AsSpan(0, 20), out _));
        Assert.False(FrameCodec.TryParseCommand([.. CommandPayloadGolden, 0x00], out _));
        Assert.False(FrameCodec.TryParseCommand(ReadOnlySpan<byte>.Empty, out _));
    }

    [Fact]
    public void TryParseAckAndTryParsePing_RequireExactLengths()
    {
        byte[] ackPayload = [0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01];
        Assert.True(FrameCodec.TryParseAck(ackPayload, out long ack));
        Assert.Equal(0x0102030405060708L, ack);

        Assert.True(FrameCodec.TryParseAck(Enumerable.Repeat((byte)0xFF, 8).ToArray(), out long negativeAck));
        Assert.Equal(-1L, negativeAck);

        Assert.False(FrameCodec.TryParseAck(ackPayload.AsSpan(0, 7), out _));
        Assert.False(FrameCodec.TryParseAck([.. ackPayload, 0x00], out _));
        Assert.False(FrameCodec.TryParseAck(ReadOnlySpan<byte>.Empty, out _));

        // Ping 无 payload：空才算合法。
        Assert.True(FrameCodec.TryParsePing(ReadOnlySpan<byte>.Empty));
        Assert.False(FrameCodec.TryParsePing([0x00]));

        // 写侧：Ack 整帧金标 length 9 = 1 + 8、type 0x22。
        byte[] ackFrame = new byte[FrameCodec.HeaderBytes + ackPayload.Length];
        Assert.Equal(ackFrame.Length, FrameCodec.WriteAck(ackFrame, 0x0102030405060708L));
        byte[] ackFrameGolden = [0x09, 0x00, 0x00, 0x00, 0x22, .. ackPayload];
        Assert.Equal(ackFrameGolden, ackFrame);
        Assert.True(FrameCodec.TryReadFrame(ackFrame, out byte ackType, out ReadOnlySpan<byte> ackFramePayload));
        Assert.Equal(FrameTypes.Ack, ackType);
        Assert.True(FrameCodec.TryParseAck(ackFramePayload, out long ackRoundTrip));
        Assert.Equal(0x0102030405060708L, ackRoundTrip);

        // 写侧：Ping 整帧金标 length 1、type 0x40、无 payload。
        byte[] pingFrame = new byte[8];
        int pingWritten = FrameCodec.WritePing(pingFrame);
        Assert.Equal(5, pingWritten);
        Assert.Equal(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x40 }, pingFrame[..pingWritten]);
        Assert.True(FrameCodec.TryReadFrame(pingFrame.AsSpan(0, pingWritten), out byte pingType, out ReadOnlySpan<byte> pingFramePayload));
        Assert.Equal(FrameTypes.Ping, pingType);
        Assert.True(FrameCodec.TryParsePing(pingFramePayload));

        Assert.Throws<ArgumentException>(() => FrameCodec.WriteAck(new byte[ackFrame.Length - 1], 0L));
        Assert.Throws<ArgumentException>(() => FrameCodec.WritePing(new byte[4]));
    }

    [Fact]
    public void HandshakeCodec_ParsesGoldenHelloAndResume()
    {
        Assert.Equal(84, HelloGolden.Length);

        Assert.True(HandshakeCodec.TryReadHello(HelloGolden, out HelloMessage hello));
        Assert.Equal((ushort)1, hello.ProtocolVersion);
        Assert.Equal((ushort)2, hello.RulesVersion);
        Assert.Equal(ContentHashGolden, hello.ContentHash);
        Assert.Equal(new byte[32], hello.PlayerToken);
        Assert.Equal((byte)0, hello.Role);
        Assert.Equal("AB12CD", hello.RoomCode);
        Assert.Equal(string.Empty, hello.Password);
        Assert.Equal("P1", hello.Name);
        Assert.Equal((ushort)7, hello.AvatarId);
        Assert.Equal(VoiceGenders.Female, hello.VoiceGender);

        // role 只认 0/1（偏移 68：2 + 2 + 32 + 32）。
        byte[] badRole = (byte[])HelloGolden.Clone();
        badRole[68] = 2;
        Assert.False(HandshakeCodec.TryReadHello(badRole, out _));

        // roomCodeLen 越界（偏移 69）。
        byte[] badRoomCodeLength = (byte[])HelloGolden.Clone();
        badRoomCodeLength[69] = 200;
        Assert.False(HandshakeCodec.TryReadHello(badRoomCodeLength, out _));

        // name 不是合法 UTF-8（偏移 79 是 name 首字节）。
        byte[] badName = (byte[])HelloGolden.Clone();
        badName[79] = 0xFF;
        Assert.False(HandshakeCodec.TryReadHello(badName, out _));

        Assert.False(HandshakeCodec.TryReadHello(HelloGolden.AsSpan(0, 74), out _));
        Assert.False(HandshakeCodec.TryReadHello(HelloGolden[..^1], out _));
        Assert.False(HandshakeCodec.TryReadHello([.. HelloGolden, 0x00], out _));

        Assert.Equal(40, ResumeGolden.Length);
        Assert.True(HandshakeCodec.TryReadResume(ResumeGolden, out ResumeMessage resume));
        Assert.Equal(ResumeTokenGolden, resume.PlayerToken);
        Assert.Equal(0x0102030405060708L, resume.LastAckSeq);

        Assert.False(HandshakeCodec.TryReadResume(ResumeGolden[..39], out _));
        Assert.False(HandshakeCodec.TryReadResume([.. ResumeGolden, 0x00], out _));
        Assert.False(HandshakeCodec.TryReadResume(ReadOnlySpan<byte>.Empty, out _));

        // 客户端写侧与读侧互逆：Hello 整帧金标 length 85 = 1 + 84、type 0x01。
        byte[] helloFrameGolden = [0x55, 0x00, 0x00, 0x00, 0x01, .. HelloGolden];
        byte[] helloBuffer = new byte[helloFrameGolden.Length];
        int helloWritten = HandshakeCodec.WriteHello(helloBuffer, hello);
        Assert.Equal(helloFrameGolden.Length, helloWritten);
        Assert.Equal(helloFrameGolden, helloBuffer[..helloWritten]);

        Assert.True(FrameCodec.TryReadFrame(helloBuffer.AsSpan(0, helloWritten), out byte helloType, out ReadOnlySpan<byte> helloPayload));
        Assert.Equal(FrameTypes.Hello, helloType);
        Assert.True(HandshakeCodec.TryReadHello(helloPayload, out HelloMessage helloRoundTrip));
        Assert.Equal(hello.ProtocolVersion, helloRoundTrip.ProtocolVersion);
        Assert.Equal(hello.RulesVersion, helloRoundTrip.RulesVersion);
        Assert.Equal(hello.ContentHash, helloRoundTrip.ContentHash);
        Assert.Equal(hello.PlayerToken, helloRoundTrip.PlayerToken);
        Assert.Equal(hello.Role, helloRoundTrip.Role);
        Assert.Equal(hello.RoomCode, helloRoundTrip.RoomCode);
        Assert.Equal(hello.Password, helloRoundTrip.Password);
        Assert.Equal(hello.Name, helloRoundTrip.Name);
        Assert.Equal(hello.AvatarId, helloRoundTrip.AvatarId);

        Assert.Throws<ArgumentException>(() =>
        {
            _ = HandshakeCodec.WriteHello(new byte[helloWritten - 1], hello);
        });
        Assert.Throws<ArgumentException>(() =>
        {
            _ = HandshakeCodec.WriteHello(helloBuffer, hello with { PlayerToken = new byte[31] });
        });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = HandshakeCodec.WriteHello(helloBuffer, hello with { Role = 2 });
        });

        // Resume 整帧金标 length 41 = 1 + 40、type 0x30。
        byte[] resumeFrameGolden = [0x29, 0x00, 0x00, 0x00, 0x30, .. ResumeGolden];
        byte[] resumeBuffer = new byte[resumeFrameGolden.Length];
        int resumeWritten = HandshakeCodec.WriteResume(resumeBuffer, resume);
        Assert.Equal(45, resumeWritten);
        Assert.Equal(resumeFrameGolden, resumeBuffer[..resumeWritten]);

        Assert.True(FrameCodec.TryReadFrame(resumeBuffer.AsSpan(0, resumeWritten), out byte resumeType, out ReadOnlySpan<byte> resumePayload));
        Assert.Equal(FrameTypes.Resume, resumeType);
        Assert.True(HandshakeCodec.TryReadResume(resumePayload, out ResumeMessage resumeRoundTrip));
        Assert.Equal(ResumeTokenGolden, resumeRoundTrip.PlayerToken);
        Assert.Equal(0x0102030405060708L, resumeRoundTrip.LastAckSeq);

        Assert.Throws<ArgumentException>(() =>
        {
            _ = HandshakeCodec.WriteResume(new byte[resumeWritten - 1], resume);
        });
    }

    [Fact]
    public void FrameWriters_ProduceGoldenBytesForWelcomeRejectBatchSyncAndPong()
    {
        WelcomeMessage welcome = new(
            2,
            WelcomeTokenGolden,
            "AB12CD",
            10,
            [new WelcomeSetting("rules", "2"), new WelcomeSetting("roomCode", "AB12CD")]);

        byte[] welcomeBuffer = new byte[256];
        int welcomeWritten = HandshakeCodec.WriteWelcome(welcomeBuffer, welcome);
        Assert.Equal(WelcomeFrameGolden.Length, welcomeWritten);
        Assert.Equal(WelcomeFrameGolden, welcomeBuffer[..welcomeWritten]);

        Assert.Throws<ArgumentException>(() =>
        {
            _ = HandshakeCodec.WriteWelcome(new byte[welcomeWritten - 1], welcome);
        });
        Assert.Throws<ArgumentException>(() =>
        {
            _ = HandshakeCodec.WriteWelcome(welcomeBuffer, welcome with { PlayerToken = new byte[31] });
        });

        byte[] rejectBuffer = new byte[16];
        int rejectWritten = HandshakeCodec.WriteReject(rejectBuffer, RejectReasons.RoomFull);
        Assert.Equal(6, rejectWritten);
        Assert.Equal(RejectFrameGolden, rejectBuffer[..rejectWritten]);

        byte[] batchBuffer = new byte[64];
        int batchWritten = BatchEncoder.Write(
            batchBuffer,
            new BatchHeader(Tick: 5, SeqBase: 10, Count: 2),
            [0x10, 0xAA, 0x11, 0xBB]);
        Assert.Equal(27, batchWritten);
        Assert.Equal(BatchFrameGolden, batchBuffer[..batchWritten]);
        Assert.True(FrameCodec.TryReadFrame(batchBuffer.AsSpan(0, batchWritten), out byte batchType, out _));
        Assert.Equal(FrameTypes.Batch, batchType);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = BatchEncoder.Write(
                new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes + 1],
                new BatchHeader(0, 1, 0),
                new byte[FrameCodec.MaxPayloadBytes - BatchEncoder.HeaderPayloadBytes + 1]);
        });

        byte[] syncBuffer = new byte[32];
        int syncWritten = SyncEncoder.Write(syncBuffer, SyncKinds.Dealer, [0x03]);
        Assert.Equal(SyncFrameGolden.Length, syncWritten);
        Assert.Equal(SyncFrameGolden, syncBuffer[..syncWritten]);

        byte[] pongBuffer = new byte[8];
        int pongWritten = SyncEncoder.WritePong(pongBuffer);
        Assert.Equal(5, pongWritten);
        Assert.Equal(PongFrameGolden, pongBuffer[..pongWritten]);
        Assert.True(FrameCodec.TryReadFrame(pongBuffer.AsSpan(0, pongWritten), out byte pongType, out ReadOnlySpan<byte> pongPayload));
        Assert.Equal(FrameTypes.Pong, pongType);
        Assert.True(pongPayload.IsEmpty);
    }
}
