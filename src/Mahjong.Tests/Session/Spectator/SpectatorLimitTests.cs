using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Spectator;

/// <summary>
/// 观战上限与槽位（T-4 §1/§6/C1/C2）：第 9 人返回 <c>Reject(reason=7)</c> 不建槽；
/// 释放后可再接入且 <c>Id</c> 从 1 单调不复用；<c>ConnectionId</c> 与座位同源；观战数与 4 座独立计数；
/// <c>limit=0</c> 关闭观战，越界抛 <c>ArgumentOutOfRangeException</c>。
/// </summary>
[Collection("network-loopback")]
public sealed class SpectatorLimitTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorLimitTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public void Directory_EnforcesRangeAndNonReusedMonotonicIds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpectatorDirectory(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpectatorDirectory(255));

        SpectatorDirectory closed = new(0);
        Assert.False(closed.TryAdd(1, 0, false, out _));
        Assert.Equal(0, closed.Count);

        SpectatorDirectory dir = new(2);
        Assert.True(dir.TryAdd(10, 0, false, out SpectatorSlot s1));
        Assert.True(dir.TryAdd(20, 5, true, out SpectatorSlot s2));
        Assert.Equal((byte)1, s1.Id);
        Assert.Equal(10, s1.ConnectionId);
        Assert.Equal((byte)2, s2.Id);
        Assert.Equal(20, s2.ConnectionId);
        Assert.False(dir.TryAdd(30, 6, false, out _));

        // 释放后可再接入，Id 递增不复用 1
        Assert.True(dir.TryRemove(10, SpectatorLeaveReason.Disconnected, out SpectatorSlot removed));
        Assert.Equal(s1, removed);
        Assert.True(dir.TryAdd(30, 7, false, out SpectatorSlot s3));
        Assert.Equal((byte)3, s3.Id);
        Assert.Equal(30, s3.ConnectionId);
        Assert.Equal(new byte[] { 2, 3 }, dir.Snapshot().Select(s => s.Id).ToArray());
    }

    [Fact]
    public async Task NinthSpectator_ReceivesRejectReason7_AndCountIsIndependentOfPlayers()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog, spectatorLimit: 8);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        List<LoopbackClient> spectators = [];
        try
        {
            for (int i = 0; i < 8; i++)
            {
                LoopbackClient c = new(host);
                spectators.Add(c);
                await c.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
                WelcomeMessage w = await c.ReadWelcomeAsync();
                Assert.Equal(byte.MaxValue, w.SelfSeat);
            }

            Assert.Equal(8, host.Spectators.Count);
            Assert.Equal(0, host.Lobby.PlayerCount);

            // 第 9 个观战被拒 Reject(7)
            await using LoopbackClient ninth = new(host);
            await ninth.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
            (byte type, byte[] payload) = await ninth.ExpectFrameAsync();
            Assert.Equal(FrameTypes.Reject, type);
            Assert.Single(payload);
            Assert.Equal(RejectReasons.SpectatorFull, payload[0]);
            await ninth.AssertClosedAsync();
            Assert.Equal(8, host.Spectators.Count);

            // 观战满员不影响真人玩家加入座位 0
            await using LoopbackClient player = new(host);
            await player.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Player));
            Assert.Equal((byte)0, (await player.ReadWelcomeAsync()).SelfSeat);
            Assert.Equal(1, host.Lobby.PlayerCount);
            Assert.Equal(8, host.Spectators.Count);
        }
        finally
        {
            foreach (LoopbackClient c in spectators)
            {
                await c.DisposeAsync();
            }
        }
    }
}
