using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Spectator;

/// <summary>
/// 观战接入与握手（T-4 §2/C3）：<c>role=1</c> 返回 <c>selfSeat=255</c>、32B 全 0 token 与六键 settings；
/// 首连链 <c>0→1→2→6→4→7</c>（3/5 不求值）；握手超时 5s 断开且不占观战槽。
/// </summary>
[Collection("network-loopback")]
public sealed class SpectatorJoinTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorJoinTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task SpectatorHello_ReturnsSelfSeat255ZeroTokenAndSixSettingsKeys()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(
            SessionTestSupport.Content,
            _tables.Catalog,
            roomCode: "SPEC01",
            spectatorLimit: 8,
            omniscient: false);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        await using LoopbackClient spectator = new(host);
        await spectator.SendAsync(NetworkTestKit.BuildHello(
            SessionTestSupport.Content,
            role: HandshakeRoles.Spectator,
            roomCode: "SPEC01"));
        WelcomeMessage welcome = await spectator.ReadWelcomeAsync();

        Assert.Equal(byte.MaxValue, welcome.SelfSeat);
        Assert.Equal(HandshakeCodec.PlayerTokenBytes, welcome.PlayerToken.Length);
        Assert.All(welcome.PlayerToken, b => Assert.Equal((byte)0, b));
        Assert.Equal("SPEC01", welcome.RoomCode);
        Assert.Equal(6, welcome.Settings.Count);
        Dictionary<string, string> map = welcome.Settings.ToDictionary(s => s.Key, s => s.Value);
        Assert.Equal("8", map["spectatorLimit"]);
        Assert.Equal("0", map["omniscientSpectator"]);
        Assert.Equal("SPEC01", map["roomCode"]);
        Assert.True(map.ContainsKey("rules"));
        Assert.True(map.ContainsKey("turnTimeoutTicks"));
        Assert.True(map.ContainsKey("responseTimeoutTicks"));
    }

    [Fact]
    public void SpectatorRejectChain_SkipsRoomFullAndTokenInvalid_AndFollowsExactOrder()
    {
        ReadOnlySpan<byte> chain = HandshakeRejectChains.For(HandshakeRoles.Spectator, false);
        Assert.Equal(
            new byte[]
            {
                RejectReasons.Protocol,
                RejectReasons.Rules,
                RejectReasons.Content,
                RejectReasons.RoomNotFound,
                RejectReasons.Password,
                RejectReasons.SpectatorFull,
            },
            chain.ToArray());

        // 即使携带非零 token，role=1 也不进重连链（无 reason 5），且不受 4 座满员（reason 3）阻挡
        SeatDirectory seats = new();
        SpectatorDirectory spectators = new(2);
        byte[] dummyToken = new byte[32];
        for (byte seat = 0; seat < 4; seat++)
        {
            dummyToken[0] = (byte)(seat + 1);
            seats.TryBind(seat, seat + 1, dummyToken, out _);
        }

        HandshakeProcessor processor = new(seats, spectators);
        HandshakeSettings settings = new(SessionTestSupport.Content.ContentHash, "ROOM01", "pw", 10, 600, 150, 2, false);
        HandshakeRoomState room = new(LobbyStates.Playing, 10);

        byte[] helloFrame = NetworkTestKit.BuildHello(
            SessionTestSupport.Content,
            playerToken: dummyToken,
            role: HandshakeRoles.Spectator,
            roomCode: "ROOM01",
            password: "pw");
        Assert.True(FrameCodec.TryReadFrame(helloFrame, out byte type, out ReadOnlySpan<byte> payload));
        HandshakeDecision decision = processor.Process(99, type, payload, in room, in settings);
        Assert.Equal(HandshakeAction.Welcome, decision.Action);
        Assert.Equal(byte.MaxValue, decision.Seat);
    }

    [Fact]
    public async Task HandshakeTimeout_ClosesWithoutAllocatingSpectatorSlot()
    {
        TcpSessionHostOptions options = new("", "", null, SessionTestSupport.Content, _tables.Catalog, SpectatorLimit: 8, HandshakeTimeoutSeconds: 1);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        await using LoopbackClient silent = new(host);
        await silent.AssertClosedAsync();
        Assert.Equal(0, host.Spectators.Count);
    }
}
