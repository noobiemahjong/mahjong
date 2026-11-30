using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Spectator;

/// <summary>
/// 观战只读约束（T-4 §5/C5）：观战连接发 <c>Command</c>/<c>Resume</c>/二次 <c>Hello</c> 一律断开 + 记宿主日志（含端点与原因）、
/// 零 <c>Submit</c>、不回 <c>Reject</c>；<c>Ping</c> 与 <c>Ack</c> 正常通行。
/// </summary>
[Collection("network-loopback")]
public sealed class SpectatorReadOnlyTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorReadOnlyTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task SpectatorCommandAndResume_CloseWithLogAndNoReject_WhilePingAndAckSucceed()
    {
        List<string> logs = [];
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options, log: logs);

        // 1. Ping 与 Ack 正常
        await using (LoopbackClient okSpec = new(host))
        {
            await okSpec.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
            _ = await okSpec.ReadWelcomeAsync();

            byte[] ping = new byte[FrameCodec.HeaderBytes];
            int pingLen = FrameCodec.WritePing(ping);
            await okSpec.SendAsync(ping[..pingLen]);

            byte[] ack = new byte[FrameCodec.HeaderBytes + sizeof(long)];
            int ackLen = FrameCodec.WriteAck(ack, 0);
            await okSpec.SendAsync(ack[..ackLen]);

            bool sawPong = false;
            using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
            while (!sawPong)
            {
                (byte Type, byte[] Payload)? frame = await okSpec.ReadFrameAsync(timeout.Token);
                Assert.NotNull(frame);
                if (frame.Value.Type == FrameTypes.Pong)
                {
                    sawPong = true;
                }
            }

            Assert.True(sawPong);
        }

        // 2. 发 Command → 直接断开（不回 Reject）+ 日志含端点与原因
        await using (LoopbackClient cmdSpec = new(host))
        {
            await cmdSpec.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
            _ = await cmdSpec.ReadWelcomeAsync();

            byte[] cmd = new byte[FrameCodec.HeaderBytes + 21];
            int len = FrameCodec.WriteCommand(cmd, new CommandMessage(1, 1, (byte)CommandVerb.Discard, 0, 0));
            await cmdSpec.SendAsync(cmd[..len]);

            // 读至关闭，期间不得收到 Reject
            using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
            while (true)
            {
                (byte Type, byte[] Payload)? frame = await cmdSpec.ReadFrameAsync(timeout.Token);
                if (frame is null)
                {
                    break;
                }

                Assert.NotEqual(FrameTypes.Reject, frame.Value.Type);
            }
        }

        Assert.Contains(logs, line => line.Contains("spectator read-only", StringComparison.Ordinal) && line.Contains("endpoint=", StringComparison.Ordinal));

        // 3. 发 Resume → 直接断开（不回 Reject）
        await using (LoopbackClient resumeSpec = new(host))
        {
            await resumeSpec.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
            _ = await resumeSpec.ReadWelcomeAsync();

            byte[] resume = new byte[FrameCodec.HeaderBytes + HandshakeCodec.PlayerTokenBytes + sizeof(long)];
            int len = HandshakeCodec.WriteResume(resume, new ResumeMessage(new byte[32], 0));
            await resumeSpec.SendAsync(resume[..len]);

            using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
            while (true)
            {
                (byte Type, byte[] Payload)? frame = await resumeSpec.ReadFrameAsync(timeout.Token);
                if (frame is null)
                {
                    break;
                }

                Assert.NotEqual(FrameTypes.Reject, frame.Value.Type);
            }
        }
    }
}
