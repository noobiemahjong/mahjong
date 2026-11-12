using System.Buffers.Binary;
using System.Collections.Concurrent;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// 坏帧（A3/C3、protocol §5）：未知 type、长度越界（&lt;1 与超 64KB）、握手前 Command 与握手前其它帧
/// 一律投关闭请求并记一行日志，不回 Reject；全部走真实回环宿主。
/// </summary>
[Collection("network-loopback")]
public sealed class BadFrameTests
{
    private readonly TableCatalogFixture _tables;

    public BadFrameTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task UnknownFrameType_IsClosedWithOneLogLineAndNoReject()
    {
        (TcpSessionHost host, Task<string> closed, ConcurrentQueue<string> log) = CreateHost();
        await using (host)
        {
            await using LoopbackClient client = new(host);
            byte[] frame = new byte[FrameCodec.HeaderBytes + 1];
            BinaryPrimitives.WriteUInt32LittleEndian(frame, 2);
            frame[FrameCodec.LengthPrefixBytes] = 0x7F;
            await client.SendAsync(frame);

            string line = await AwaitCloseLineAsync(host, closed, log);
            Assert.Contains("reason=malformed-frame", line, StringComparison.Ordinal);
            await AssertNoRejectThenEofAsync(client);
        }
    }

    [Fact]
    public async Task ZeroLengthPrefix_IsClosedWithOneLogLineAndNoReject()
    {
        (TcpSessionHost host, Task<string> closed, ConcurrentQueue<string> log) = CreateHost();
        await using (host)
        {
            await using LoopbackClient client = new(host);
            await client.SendAsync(new byte[FrameCodec.LengthPrefixBytes]);

            string line = await AwaitCloseLineAsync(host, closed, log);
            Assert.Contains("reason=malformed-frame", line, StringComparison.Ordinal);
            await AssertNoRejectThenEofAsync(client);
        }
    }

    [Fact]
    public async Task DeclaredLengthBeyondMaxFrame_IsClosedWithOneLogLineAndNoReject()
    {
        (TcpSessionHost host, Task<string> closed, ConcurrentQueue<string> log) = CreateHost();
        await using (host)
        {
            await using LoopbackClient client = new(host);
            await client.SendAsync(BeyondMaxPrefix(0x00020000));

            string line = await AwaitCloseLineAsync(host, closed, log);
            Assert.Contains("reason=malformed-frame", line, StringComparison.Ordinal);
            await AssertNoRejectThenEofAsync(client);
        }
    }

    [Fact]
    public async Task DeclaredLengthJustOverMaxFrame_IsClosedWithOneLogLineAndNoReject()
    {
        (TcpSessionHost host, Task<string> closed, ConcurrentQueue<string> log) = CreateHost();
        await using (host)
        {
            await using LoopbackClient client = new(host);
            await client.SendAsync(BeyondMaxPrefix((uint)FrameCodec.MaxFrameBytes + 1));

            string line = await AwaitCloseLineAsync(host, closed, log);
            Assert.Contains("reason=malformed-frame", line, StringComparison.Ordinal);
            await AssertNoRejectThenEofAsync(client);
        }
    }

    [Fact]
    public async Task CommandBeforeHello_IsClosedWithOneLogLineAndNoReject()
    {
        (TcpSessionHost host, Task<string> closed, ConcurrentQueue<string> log) = CreateHost();
        await using (host)
        {
            await using LoopbackClient client = new(host);
            byte[] frame = new byte[FrameCodec.HeaderBytes + 21];
            int length = FrameCodec.WriteCommand(frame, new CommandMessage(0, 0, (byte)1, 0, 0));
            await client.SendAsync(frame[..length]);

            string line = await AwaitCloseLineAsync(host, closed, log);
            Assert.Contains("reason=unexpected-frame", line, StringComparison.Ordinal);
            await AssertNoRejectThenEofAsync(client);
        }
    }

    [Fact]
    public async Task PingBeforeHello_IsClosedWithOneLogLineAndNoReject()
    {
        (TcpSessionHost host, Task<string> closed, ConcurrentQueue<string> log) = CreateHost();
        await using (host)
        {
            await using LoopbackClient client = new(host);
            byte[] frame = new byte[FrameCodec.HeaderBytes];
            int length = FrameCodec.WritePing(frame);
            await client.SendAsync(frame[..length]);

            string line = await AwaitCloseLineAsync(host, closed, log);
            Assert.Contains("reason=unexpected-frame", line, StringComparison.Ordinal);
            await AssertNoRejectThenEofAsync(client);
        }
    }

    private (TcpSessionHost Host, Task<string> Closed, ConcurrentQueue<string> Log) CreateHost()
    {
        TaskCompletionSource<string> closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<string> log = new();
        TcpSessionHost host = new(
            NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog),
            new TestSessionHostFactory(),
            TimeProvider.System,
            message =>
            {
                log.Enqueue(message);
                if (message.Contains("closed reason=", StringComparison.Ordinal))
                {
                    closed.TrySetResult(message);
                }
            });
        host.Bind(0);
        host.Start();
        return (host, closed.Task, log);
    }

    private static async Task<string> AwaitCloseLineAsync(
        TcpSessionHost host,
        Task<string> closed,
        ConcurrentQueue<string> log)
    {
        string line = await closed.WaitAsync(NetworkTestKit.FrameTimeout);
        Assert.False(string.IsNullOrWhiteSpace(line));
        Assert.Equal(1, log.Count(message => message.Contains("closed reason=", StringComparison.Ordinal)));
        Assert.DoesNotContain(log, message => message.Contains("handshake-reject", StringComparison.Ordinal));
        Assert.True(host.Lobby.IsWaiting);
        return line;
    }

    private static byte[] BeyondMaxPrefix(uint declaredLength)
    {
        byte[] frame = new byte[FrameCodec.LengthPrefixBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, declaredLength);
        return frame;
    }

    private static async Task AssertNoRejectThenEofAsync(LoopbackClient client)
    {
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (true)
        {
            (byte Type, byte[] Payload)? frame = await client.ReadFrameAsync(timeout.Token);
            if (frame is null)
            {
                return;
            }

            Assert.NotEqual(FrameTypes.Reject, frame.Value.Type);
        }
    }
}
