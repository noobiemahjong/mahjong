using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Spectator;

/// <summary>
/// 全知观战与运行期开关（C3/C6）：
/// <c>omniscientSpectator=1</c> 时经全景流（255）下发 <c>SyncBatch</c>，四家发牌 <c>CardReveal(Deal)</c> 全量可见；
/// 仅 Waiting 期 <c>TryUpdateLobbySettings</c> 可改，<c>Playing</c> 后返回 false。
/// </summary>
[Collection("network-loopback")]
public sealed class SpectatorOmniscientTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorOmniscientTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task OmniscientSpectator_ReceivesFullDealCardReveals_AndSettingsLockAfterStart()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(
            SessionTestSupport.Content,
            _tables.Catalog,
            spectatorLimit: 8,
            omniscient: false);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        // Waiting 期开启全知观战
        Assert.True(host.TryUpdateLobbySettings(spectatorLimit: 4, omniscientSpectator: true));

        await using LoopbackClient player = new(host);
        await player.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        Assert.Equal((byte)0, (await player.ReadWelcomeAsync()).SelfSeat);

        await NetworkTestKit.WaitUntilAsync(() => host.Lobby.PlayerCount == 1, "等待房主加入。");

        await using LoopbackClient omniSpec = new(host);
        await omniSpec.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
        WelcomeMessage omniWelcome = await omniSpec.ReadWelcomeAsync();
        Dictionary<string, string> settings = omniWelcome.Settings.ToDictionary(s => s.Key, s => s.Value);
        Assert.Equal("1", settings["omniscientSpectator"]);
        Assert.Equal("4", settings["spectatorLimit"]);

        byte[] start = new byte[FrameCodec.HeaderBytes + 21];
        int len = FrameCodec.WriteCommand(start, new CommandMessage(0, 1, LobbyVerbs.Start, 0, 0));
        await player.SendAsync(start[..len]);
        await NetworkTestKit.WaitUntilAsync(() => host.Lobby.IsPlaying, "等待开局。");

        // Playing 期不可修改设置
        Assert.False(host.TryUpdateLobbySettings(spectatorLimit: 0, omniscientSpectator: false));

        // 验证全知观战通过 SyncBatch 收到四家全部发牌 CardReveal(Deal)
        HashSet<byte> revealedDealSeats = [];
        long expectedSeq = 1;
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (revealedDealSeats.Count < GameState.PlayerCount)
        {
            (byte Type, byte[] Payload)? frame = await omniSpec.ReadFrameAsync(timeout.Token);
            Assert.NotNull(frame);
            if (frame.Value.Type != FrameTypes.SyncBatch)
            {
                continue;
            }

            Assert.True(SyncBatchCodec.TryReadPayload(frame.Value.Payload, out SyncBatchHeader header, out SyncBatchRecord[] records));
            if (header.SeqBase > 0)
            {
                Assert.Equal(expectedSeq, header.SeqBase);
                expectedSeq += header.Count;
            }

            foreach (SyncBatchRecord record in records)
            {
                if (record.Kind == SyncBatchRecordKind.CardReveal
                    && record.Zone == ZoneKind.Hand
                    && record.Reason == (byte)RevealReason.Deal)
                {
                    Assert.InRange(record.TileId, (ushort)1, (ushort)136);
                    revealedDealSeats.Add(record.Seat);
                }
            }
        }

        Assert.Equal(GameState.PlayerCount, revealedDealSeats.Count);
    }
}
