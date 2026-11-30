using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Session.Stream;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Spectator;

/// <summary>
/// 全知观战与运行期开关（T-4 §3/§6/C7）：
/// <c>omniscientSpectator=1</c> 时经 <c>GetStream(255)</c>（全景流）下发，四家 <c>Deal</c> 全量可见；
/// 关闭态恒 <c>ForSpectator</c>；仅 Waiting 期 <c>TryUpdateLobbySettings</c> 可改，<c>Playing</c> 后返回 false。
/// </summary>
[Collection("network-loopback")]
public sealed class SpectatorOmniscientTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorOmniscientTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task OmniscientSpectator_ReceivesFullDealTiles_AndSettingsLockAfterStart()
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

        // 等一拍让 TryUpdateLobbySettings 在 PumpLobby 生效
        await NetworkTestKit.WaitUntilAsync(() =>
        {
            return host.Lobby.PlayerCount == 1;
        }, "等待房主加入。");

        // 开局后不可再改设置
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

        // 验证全知观战收到的 Deal 帧含完整手牌（长度 > 2B，可按 ForPanorama 解码）
        bool sawFullDeal = false;
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (!sawFullDeal)
        {
            (byte Type, byte[] Payload)? frame = await omniSpec.ReadFrameAsync(timeout.Token);
            Assert.NotNull(frame);
            if (frame.Value.Type != FrameTypes.Batch)
            {
                continue;
            }

            Assert.True(BatchFrameReader.TryDecode(
                frame.Value.Payload,
                SubFrameProfile.Live,
                VisibilityPolicy.ForPanorama(),
                out BatchFrame decoded));
            foreach ((byte eventType, ReadOnlyMemory<byte> payload) in decoded.Frames)
            {
                if (eventType == (byte)StreamEventKind.Deal && payload.Length > 2)
                {
                    sawFullDeal = true;
                    break;
                }
            }
        }

        Assert.True(sawFullDeal);
    }
}
