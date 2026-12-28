using System.Buffers.Binary;
using System.Text;
using Mahjong.Core.Protocol;
using Xunit;

namespace Mahjong.Tests.Core.Protocol;

public sealed class SeatProfilesCodecTests
{
    [Fact]
    public void Hello_RoundTripsVoiceGender_AndRejectsInvalidValue()
    {
        byte[] hash = Enumerable.Repeat((byte)0x11, HandshakeCodec.ContentHashBytes).ToArray();
        byte[] token = new byte[HandshakeCodec.PlayerTokenBytes];
        HelloMessage hello = new(
            ProtocolVersion.Value,
            RulesVersion.Value,
            hash,
            token,
            HandshakeRoles.Player,
            "",
            "",
            "螺蛳粉",
            5,
            VoiceGenders.Male);

        int payloadBytes = HandshakeCodec.MinHelloPayloadBytes + Encoding.UTF8.GetByteCount(hello.Name);
        byte[] frame = new byte[FrameCodec.HeaderBytes + payloadBytes];
        int written = HandshakeCodec.WriteHello(frame, hello);

        Assert.True(FrameCodec.TryReadFrame(frame.AsSpan(0, written), out byte type, out ReadOnlySpan<byte> payload));
        Assert.Equal(FrameTypes.Hello, type);
        Assert.True(HandshakeCodec.TryReadHello(payload, out HelloMessage decoded));
        Assert.Equal(VoiceGenders.Male, decoded.VoiceGender);
        Assert.Equal((ushort)5, decoded.AvatarId);
        Assert.Equal("螺蛳粉", decoded.Name);

        byte[] badPayload = payload.ToArray();
        badPayload[^1] = 2;
        Assert.False(HandshakeCodec.TryReadHello(badPayload, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => HandshakeCodec.WriteHello(frame, hello with { VoiceGender = 2 }));
    }

    [Fact]
    public void SeatProfiles_RoundTripsFourSeats_AndRejectsInvalidPayloads()
    {
        SeatProfileEntry[] input =
        [
            new(true, false, 3, VoiceGenders.Male, "房主张三"),
            new(true, false, 12, VoiceGenders.Female, "李四"),
            new(true, true, 7, VoiceGenders.Male, string.Empty),
            new(false, false, 0, VoiceGenders.Female, string.Empty),
        ];

        int bodyBytes = SeatProfilesCodec.MeasurePayloadBytes(input);
        byte[] body = new byte[bodyBytes];
        int written = SeatProfilesCodec.WritePayload(body, input);
        Assert.Equal(bodyBytes, written);

        Assert.True(SeatProfilesCodec.TryReadPayload(body, out SeatProfileEntry[] decoded));
        Assert.Equal(input, decoded);

        // 截断
        Assert.False(SeatProfilesCodec.TryReadPayload(body.AsSpan(0, body.Length - 1), out _));

        // 尾随字节
        byte[] withTail = [.. body, 0];
        Assert.False(SeatProfilesCodec.TryReadPayload(withTail, out _));

        // 非法 occupied 标志
        byte[] badOccupied = body.ToArray();
        badOccupied[0] = 2;
        Assert.False(SeatProfilesCodec.TryReadPayload(badOccupied, out _));

        // 非法 voiceGender
        byte[] badGender = body.ToArray();
        badGender[4] = 9;
        Assert.False(SeatProfilesCodec.TryReadPayload(badGender, out _));

        // 非法 UTF-8
        byte[] badUtf8 = body.ToArray();
        badUtf8[SeatProfilesCodec.EntryHeaderBytes] = 0xFF;
        Assert.False(SeatProfilesCodec.TryReadPayload(badUtf8, out _));

        // 通过 SyncEncoder 包装后仍可读取
        byte[] frame = new byte[FrameCodec.HeaderBytes + SyncEncoder.KindBytes + bodyBytes];
        int frameBytes = SyncEncoder.Write(frame, SyncKinds.SeatProfiles, body);
        Assert.True(FrameCodec.TryReadFrame(frame.AsSpan(0, frameBytes), out byte frameType, out ReadOnlySpan<byte> syncPayload));
        Assert.Equal(FrameTypes.Sync, frameType);
        Assert.Equal(SyncKinds.SeatProfiles, syncPayload[0]);
        Assert.True(SeatProfilesCodec.TryReadPayload(syncPayload[1..], out SeatProfileEntry[] viaSync));
        Assert.Equal(input, viaSync);
    }

    [Fact]
    public void SeatProfiles_WritePayload_RejectsInvalidVoiceGenderAndCount()
    {
        SeatProfileEntry[] wrongCount = [new(false, false, 0, VoiceGenders.Female, string.Empty)];
        Assert.Throws<ArgumentException>(() => SeatProfilesCodec.MeasurePayloadBytes(wrongCount));

        SeatProfileEntry[] badGender =
        [
            new(true, false, 1, 2, "A"),
            default,
            default,
            default,
        ];
        byte[] buf = new byte[128];
        Assert.Throws<ArgumentOutOfRangeException>(() => SeatProfilesCodec.WritePayload(buf, badGender));
    }

    [Fact]
    public void VoiceGenders_ForAvatar_MapsAll18AvatarsByGender()
    {
        HashSet<ushort> maleAvatars = [1, 3, 4, 7, 8, 9, 10, 14, 15, 18];
        for (ushort id = 1; id <= 18; id++)
        {
            byte expected = maleAvatars.Contains(id) ? VoiceGenders.Male : VoiceGenders.Female;
            Assert.Equal(expected, VoiceGenders.ForAvatar(id));
        }

        Assert.Equal(VoiceGenders.Female, VoiceGenders.ForAvatar(0));
        Assert.Equal(VoiceGenders.Female, VoiceGenders.ForAvatar(19));
    }
}
