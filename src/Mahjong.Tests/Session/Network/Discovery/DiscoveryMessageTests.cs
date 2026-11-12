using System.Buffers.Binary;
using System.Net;
using System.Text;
using Mahjong.Session.Network.Discovery;
using Xunit;

namespace Mahjong.Tests.Session.Network.Discovery;

/// <summary>
/// 发现报文编解码：请求 9 字节金标、应答 14 字段布局与往返、569/1024 上界、十类坏帧整帧丢弃、写侧拒写。
/// 期望值按 T-1 §2 的偏移手算，不由被测编码器生成。
/// </summary>
public sealed class DiscoveryMessageTests
{
    /// <summary>请求金标：MJDP + 版本 1 + nonce 0x01020304 的小端字节。</summary>
    private static readonly byte[] RequestGolden = [0x4D, 0x4A, 0x44, 0x50, 0x01, 0x04, 0x03, 0x02, 0x01];

    /// <summary>应答来源端点。</summary>
    private static readonly IPEndPoint Source = new(IPAddress.Parse("127.0.0.1"), 41000);

    [Fact]
    public void EncodeRequest_MatchesGoldenBytes()
    {
        byte[] request = DiscoveryMessage.EncodeRequest(0x01020304);

        Assert.Equal(DiscoveryMessage.RequestLength, request.Length);
        Assert.Equal(RequestGolden, request);
        Assert.Equal("MJDP"u8.ToArray(), request[..4]);

        Assert.True(DiscoveryMessage.TryParseRequest(request, out uint nonce));
        Assert.Equal(0x01020304u, nonce);
    }

    [Fact]
    public void TryParseRequest_RejectsWrongLengthMagicAndVersion()
    {
        byte[] valid = DiscoveryMessage.EncodeRequest(7u);
        byte[] longer = [.. valid, 0x00];
        byte[] badMagic = (byte[])valid.Clone();
        badMagic[0] = (byte)'X';
        byte[] badVersion = (byte[])valid.Clone();
        badVersion[4] = 2;

        Assert.False(DiscoveryMessage.TryParseRequest(valid.AsSpan(0, 8), out _));
        Assert.False(DiscoveryMessage.TryParseRequest(longer, out _));
        Assert.False(DiscoveryMessage.TryParseRequest(badMagic, out _));
        Assert.False(DiscoveryMessage.TryParseRequest(badVersion, out _));
        Assert.False(DiscoveryMessage.TryParseRequest(ReadOnlySpan<byte>.Empty, out _));

        Assert.True(DiscoveryMessage.TryParseRequest(valid, out uint nonce));
        Assert.Equal(7u, nonce);
    }

    [Fact]
    public void EncodeResponse_MatchesFourteenFieldLayout()
    {
        const uint Nonce = 0xDEADBEEF;
        TestAdvertisement advertisement = new()
        {
            RoomCode = "AB12CD",
            RoomName = "测试房间",
            HostName = "Host-7",
            Players = 3,
            MaxPlayers = 6,
            GamePort = 42001,
            ProtocolVersion = Mahjong.Core.Protocol.ProtocolVersion.Value,
            RulesVersion = Mahjong.Core.Protocol.RulesVersion.Value,
            ContentHash = TestAdvertisement.CreateHash(0x40),
            TickRate = 30,
            HasPassword = true,
            IsPlaying = true,
        };

        byte[] payload = DiscoveryMessage.EncodeResponse(Nonce, advertisement);

        byte[] roomNameBytes = Encoding.UTF8.GetBytes(advertisement.RoomName);
        byte[] hostNameBytes = Encoding.UTF8.GetBytes(advertisement.HostName);
        int expectedLength = DiscoveryMessage.RequestLength + 1 + roomNameBytes.Length + 1 + hostNameBytes.Length + 48;
        Assert.Equal(expectedLength, payload.Length);

        // 字段 1-3：魔数、版本、nonce 原值回显。
        Assert.Equal("MJDP"u8.ToArray(), payload[..4]);
        Assert.Equal((byte)1, payload[4]);
        Assert.Equal(Nonce, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(5, 4)));

        // 字段 4-5：名字长度前缀与 UTF-8 字节。
        Assert.Equal((byte)roomNameBytes.Length, payload[9]);
        Assert.Equal(roomNameBytes, payload.AsSpan(10, roomNameBytes.Length).ToArray());
        int hostNameLengthOffset = 10 + roomNameBytes.Length;
        Assert.Equal((byte)hostNameBytes.Length, payload[hostNameLengthOffset]);
        Assert.Equal(hostNameBytes, payload.AsSpan(hostNameLengthOffset + 1, hostNameBytes.Length).ToArray());

        // 字段 6-14：固定尾段。
        int tailOffset = hostNameLengthOffset + 1 + hostNameBytes.Length;
        Assert.Equal(Encoding.ASCII.GetBytes(advertisement.RoomCode), payload.AsSpan(tailOffset, 6).ToArray());
        Assert.Equal(advertisement.Players, payload[tailOffset + 6]);
        Assert.Equal(advertisement.MaxPlayers, payload[tailOffset + 7]);
        Assert.Equal(advertisement.GamePort, BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(tailOffset + 8, 2)));
        Assert.Equal(advertisement.ProtocolVersion, BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(tailOffset + 10, 2)));
        Assert.Equal(advertisement.RulesVersion, BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(tailOffset + 12, 2)));
        Assert.Equal(advertisement.ContentHash.ToArray(), payload.AsSpan(tailOffset + 14, 32).ToArray());
        Assert.Equal(advertisement.TickRate, payload[tailOffset + 46]);
        Assert.Equal((byte)0x03, payload[tailOffset + 47]);

        // 同一帧解析回来：14 个字段逐一相等。
        Assert.True(DiscoveryMessage.TryParseResponse(
            payload,
            Source,
            12345L,
            advertisement.ContentHash.Span,
            out uint echoed,
            out RoomCandidate? candidate));
        Assert.NotNull(candidate);
        RoomCandidate room = candidate!;
        Assert.Equal(Nonce, echoed);
        Assert.Equal(Source, room.EndPoint);
        Assert.Equal("AB12CD", room.RoomCode);
        Assert.Equal("测试房间", room.RoomName);
        Assert.Equal("Host-7", room.HostName);
        Assert.Equal(advertisement.Players, room.Players);
        Assert.Equal(advertisement.MaxPlayers, room.MaxPlayers);
        Assert.Equal(advertisement.GamePort, room.GamePort);
        Assert.Equal(advertisement.ProtocolVersion, room.ProtocolVersion);
        Assert.Equal(advertisement.RulesVersion, room.RulesVersion);
        Assert.Equal(advertisement.ContentHash.ToArray(), room.ContentHash.ToArray());
        Assert.Equal(advertisement.TickRate, room.TickRate);
        Assert.True(room.HasPassword);
        Assert.True(room.IsPlaying);
        Assert.Equal(12345L, room.LastSeenTimestamp);
        Assert.True(room.Compatible);
        Assert.Equal("", room.IncompatibleReasonKey);
    }

    [Fact]
    public void Limits_MatchSpecAndBoundResponseLength()
    {
        Assert.Equal(1024, DiscoveryLimits.MaxDatagramBytes);
        Assert.Equal(569, DiscoveryLimits.MaxResponseBytes);

        TestAdvertisement longest = new()
        {
            RoomName = new string('R', 255),
            HostName = new string('H', 255),
        };
        Assert.Equal(DiscoveryLimits.MaxResponseBytes, DiscoveryMessage.EncodeResponse(1u, longest).Length);

        TestAdvertisement shortest = new() { RoomName = "", HostName = "" };
        Assert.Equal(59, DiscoveryMessage.EncodeResponse(1u, shortest).Length);
    }

    [Fact]
    public void RejectsTenMalformedResponses()
    {
        TestAdvertisement advertisement = new() { RoomName = "Room", HostName = "Host", RoomCode = "AB12CD", Players = 1 };
        byte[] valid = DiscoveryMessage.EncodeResponse(9u, advertisement);
        int roomNameLengthOffset = DiscoveryMessage.RequestLength;
        int hostNameLengthOffset = roomNameLengthOffset + 1 + advertisement.RoomName.Length;
        int tailOffset = hostNameLengthOffset + 1 + advertisement.HostName.Length;
        int flagsOffset = valid.Length - 1;

        byte[] badUtf8 = DiscoveryMessage.EncodeResponse(9u, new TestAdvertisement { RoomName = "\u00e9", HostName = "Host" });
        badUtf8[11] = 0x28;

        (string Name, byte[] Payload)[] cases =
        [
            ("截断最后一字节", valid[..^1]),
            ("多出一字节", [.. valid, 0x00]),
            ("房间名长度大于实长", Mutate(valid, roomNameLengthOffset, (byte)(advertisement.RoomName.Length + 1))),
            ("房间名长度小于实长", Mutate(valid, roomNameLengthOffset, (byte)(advertisement.RoomName.Length - 1))),
            ("坏 UTF-8 房间名", badUtf8),
            ("roomCode 含 0x7F", Mutate(valid, tailOffset, 0x7F)),
            ("roomCode 中间含 0x00", Mutate(valid, tailOffset + 2, 0x00)),
            ("flags 高位非 0", Mutate(valid, flagsOffset, (byte)(valid[flagsOffset] | 0x04))),
            ("版本非 1", Mutate(valid, 4, 2)),
            ("魔数不符", Mutate(valid, 0, (byte)'X')),
        ];

        Assert.Equal(10, cases.Length);
        foreach ((string name, byte[] payload) in cases)
        {
            Assert.False(
                DiscoveryMessage.TryParseResponse(payload, Source, 0L, advertisement.ContentHash.Span, out _, out RoomCandidate? candidate),
                name);
            Assert.Null(candidate);
        }

        // 正对照：同一构造路径下未变形的应答必须能解析，证明上面的丢弃是变形导致的。
        Assert.True(DiscoveryMessage.TryParseResponse(valid, Source, 0L, advertisement.ContentHash.Span, out _, out RoomCandidate? accepted));
        Assert.NotNull(accepted);
    }

    [Fact]
    public void RejectsInvalidAdvertisementsOnWrite()
    {
        Assert.Throws<ArgumentNullException>(() => DiscoveryMessage.EncodeResponse(1u, null!));
        Assert.Throws<ArgumentException>(
            () => DiscoveryMessage.EncodeResponse(1u, new TestAdvertisement { RoomName = new string('N', 256) }));
        Assert.Throws<ArgumentException>(
            () => DiscoveryMessage.EncodeResponse(1u, new TestAdvertisement { HostName = new string('N', 256) }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => DiscoveryMessage.EncodeResponse(1u, new TestAdvertisement { TickRate = 0 }));
        Assert.Throws<ArgumentException>(
            () => DiscoveryMessage.EncodeResponse(1u, new TestAdvertisement { Players = 5, MaxPlayers = 4 }));
        Assert.Throws<ArgumentException>(
            () => DiscoveryMessage.EncodeResponse(1u, new TestAdvertisement { ContentHash = new byte[31] }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => DiscoveryMessage.EncodeResponse(1u, new TestAdvertisement { RoomCode = "ABCDE" }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => DiscoveryMessage.EncodeResponse(1u, new TestAdvertisement { RoomCode = "ABC\u007fDE" }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => DiscoveryMessage.EncodeResponse(1u, new TestAdvertisement { RoomCode = "ABC\tDEF" }));

        // 255 字节名字与 6 位房间码是合法上界，必须能编码。
        TestAdvertisement accepted = new()
        {
            RoomName = new string('N', 255),
            HostName = new string('H', 255),
            RoomCode = "ABC123",
        };
        Assert.Equal(DiscoveryLimits.MaxResponseBytes, DiscoveryMessage.EncodeResponse(1u, accepted).Length);
    }

    private static byte[] Mutate(byte[] source, int offset, byte value)
    {
        byte[] copy = (byte[])source.Clone();
        copy[offset] = value;
        return copy;
    }
}
