using System.Net;
using Mahjong.Core.Content;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// 拒绝链（A5/C5）：首连 <c>0→1→2→6→4→3→7</c>、重连 <c>0→1→2→6→5</c>，
/// <c>3</c> 只对 role=0、<c>7</c> 只对 role=1、<c>5</c> 只在重连链，链内取最小、不跨链；
/// 命中即写 Reject 并关连接。全部走真实回环。
/// </summary>
[Collection("network-loopback")]
public sealed class RejectTests
{
    private readonly TableCatalogFixture _tables;

    public RejectTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task ProtocolMismatch_RejectsReasonZero()
    {
        ContentCatalog content = SessionTestSupport.Content;
        await using TcpSessionHost host = NetworkTestKit.CreateHost(NetworkTestKit.CreateOptions(content, _tables.Catalog));
        await using LoopbackClient client = new(host);

        await client.SendAsync(NetworkTestKit.BuildHello(content, protocolVersion: (ushort)(ProtocolVersion.Value + 1)));

        Assert.Equal(RejectReasons.Protocol, await client.ReadRejectAsync());
        await client.AssertClosedAsync();
    }

    [Fact]
    public async Task RulesMismatch_RejectsReasonOne()
    {
        ContentCatalog content = SessionTestSupport.Content;
        await using TcpSessionHost host = NetworkTestKit.CreateHost(NetworkTestKit.CreateOptions(content, _tables.Catalog));
        await using LoopbackClient client = new(host);

        await client.SendAsync(NetworkTestKit.BuildHello(content, rulesVersion: (ushort)(RulesVersion.Value + 1)));

        Assert.Equal(RejectReasons.Rules, await client.ReadRejectAsync());
        await client.AssertClosedAsync();
    }

    [Fact]
    public async Task ContentMismatch_RejectsReasonTwo()
    {
        ContentCatalog content = SessionTestSupport.Content;
        await using TcpSessionHost host = NetworkTestKit.CreateHost(NetworkTestKit.CreateOptions(content, _tables.Catalog));
        await using LoopbackClient client = new(host);

        await client.SendAsync(NetworkTestKit.BuildHello(content, contentHash: new byte[HandshakeCodec.ContentHashBytes]));

        Assert.Equal(RejectReasons.Content, await client.ReadRejectAsync());
        await client.AssertClosedAsync();
    }

    [Fact]
    public async Task RoomCodeMismatch_RejectsReasonSix()
    {
        ContentCatalog content = SessionTestSupport.Content;
        await using TcpSessionHost host = NetworkTestKit.CreateHost(
            NetworkTestKit.CreateOptions(content, _tables.Catalog, roomCode: "ROOM42"));
        await using LoopbackClient client = new(host);

        await client.SendAsync(NetworkTestKit.BuildHello(content, roomCode: "OTHER1"));

        Assert.Equal(RejectReasons.RoomNotFound, await client.ReadRejectAsync());
        await client.AssertClosedAsync();
    }

    [Fact]
    public async Task PasswordMismatch_RejectsReasonFour()
    {
        ContentCatalog content = SessionTestSupport.Content;
        await using TcpSessionHost host = NetworkTestKit.CreateHost(
            NetworkTestKit.CreateOptions(content, _tables.Catalog, roomCode: "ROOM42", password: "secret"));
        await using LoopbackClient client = new(host);

        await client.SendAsync(NetworkTestKit.BuildHello(content, roomCode: "ROOM42", password: "wrong"));

        Assert.Equal(RejectReasons.Password, await client.ReadRejectAsync());
        await client.AssertClosedAsync();
    }

    [Fact]
    public async Task SeatFull_RejectsReasonThreeForPlayerButStillWelcomesSpectator()
    {
        ContentCatalog content = SessionTestSupport.Content;
        await using TcpSessionHost host = NetworkTestKit.CreateHost(NetworkTestKit.CreateOptions(content, _tables.Catalog));
        List<LoopbackClient> players = [];
        try
        {
            for (int index = 0; index < SeatDirectory.SeatCount; index++)
            {
                LoopbackClient player = new(host);
                players.Add(player);
                await player.SendAsync(NetworkTestKit.BuildHello(content));
                await player.ReadWelcomeAsync();
            }

            await using LoopbackClient latePlayer = new(host);
            await latePlayer.SendAsync(NetworkTestKit.BuildHello(content));
            Assert.Equal(RejectReasons.RoomFull, await latePlayer.ReadRejectAsync());
            await latePlayer.AssertClosedAsync();

            // 3 只对 role=0：座位满不影响观战。
            await using LoopbackClient spectator = new(host);
            await spectator.SendAsync(NetworkTestKit.BuildHello(content, role: HandshakeRoles.Spectator));
            Assert.Equal(byte.MaxValue, (await spectator.ReadWelcomeAsync()).SelfSeat);
        }
        finally
        {
            foreach (LoopbackClient player in players)
            {
                await player.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task SpectatorFull_RejectsReasonSeven()
    {
        ContentCatalog content = SessionTestSupport.Content;
        await using TcpSessionHost host = NetworkTestKit.CreateHost(
            NetworkTestKit.CreateOptions(content, _tables.Catalog, spectatorLimit: 0));
        await using LoopbackClient client = new(host);

        await client.SendAsync(NetworkTestKit.BuildHello(content, role: HandshakeRoles.Spectator));

        Assert.Equal(RejectReasons.SpectatorFull, await client.ReadRejectAsync());
        await client.AssertClosedAsync();
        Assert.Equal(0, host.Spectators.Count);
    }

    [Fact]
    public async Task ReconnectChain_TakesSmallestReasonAndNeverFallsBackToRoomFull()
    {
        ContentCatalog content = SessionTestSupport.Content;
        await using TcpSessionHost host = NetworkTestKit.CreateHost(NetworkTestKit.CreateOptions(content, _tables.Catalog));
        List<LoopbackClient> players = [];
        try
        {
            for (int index = 0; index < SeatDirectory.SeatCount; index++)
            {
                LoopbackClient player = new(host);
                players.Add(player);
                await player.SendAsync(NetworkTestKit.BuildHello(content));
                await player.ReadWelcomeAsync();
            }

            byte[] unknownToken = new byte[HandshakeCodec.PlayerTokenBytes];
            Array.Fill(unknownToken, (byte)0xAB);

            // 满座 + 未知 token：走重连链，落 5 而不是首连链的 3。
            await using LoopbackClient unknown = new(host);
            await unknown.SendAsync(NetworkTestKit.BuildHello(content, playerToken: unknownToken));
            Assert.Equal(RejectReasons.TokenInvalid, await unknown.ReadRejectAsync());
            await unknown.AssertClosedAsync();

            // 同链取最小：协议版本与 token 同时不合法时落 0。
            await using LoopbackClient mismatched = new(host);
            await mismatched.SendAsync(NetworkTestKit.BuildHello(
                content,
                playerToken: unknownToken,
                protocolVersion: (ushort)(ProtocolVersion.Value + 1)));
            Assert.Equal(RejectReasons.Protocol, await mismatched.ReadRejectAsync());
            await mismatched.AssertClosedAsync();

            // 首连链（token 全 0）在满座时落 3：5 只在重连链。
            await using LoopbackClient newcomer = new(host);
            await newcomer.SendAsync(NetworkTestKit.BuildHello(content));
            Assert.Equal(RejectReasons.RoomFull, await newcomer.ReadRejectAsync());
            await newcomer.AssertClosedAsync();
        }
        finally
        {
            foreach (LoopbackClient player in players)
            {
                await player.DisposeAsync();
            }
        }
    }
}
