using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Session.Sync;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Server;

public sealed class VersionHandshakeTests
{
    private static readonly Lazy<ContentCatalog> ContentHolder =
        new(static () => ContentCatalog.Load(RepoPaths.ContentDirectory));

    private static readonly Lazy<TableCatalog> TablesHolder =
        new(static () => TableCatalog.Load(RepoPaths.TablesDirectory));

    private static ContentCatalog Content => ContentHolder.Value;

    private static TableCatalog Tables => TablesHolder.Value;

    [Fact]
    public void RejectReasonTexts_CoversAllKnownReasons_AndClassifiesVersionMismatch()
    {
        for (byte reason = 0; reason <= 7; reason++)
        {
            string text = RejectReasonTexts.Describe(reason);
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.DoesNotContain("原因 " + reason, text);
        }

        Assert.True(RejectReasonTexts.IsVersionMismatch(RejectReasons.Protocol));
        Assert.True(RejectReasonTexts.IsVersionMismatch(RejectReasons.Rules));
        Assert.True(RejectReasonTexts.IsVersionMismatch(RejectReasons.Content));
        Assert.False(RejectReasonTexts.IsVersionMismatch(RejectReasons.RoomFull));
        Assert.False(RejectReasonTexts.IsVersionMismatch(RejectReasons.Password));
        Assert.False(RejectReasonTexts.IsVersionMismatch(RejectReasons.TokenInvalid));
        Assert.False(RejectReasonTexts.IsVersionMismatch(RejectReasons.RoomNotFound));
        Assert.False(RejectReasonTexts.IsVersionMismatch(RejectReasons.SpectatorFull));
        Assert.Contains("99", RejectReasonTexts.Describe(99));
    }

    [Theory]
    [InlineData(RejectReasons.Protocol)]
    [InlineData(RejectReasons.Rules)]
    [InlineData(RejectReasons.Content)]
    public async Task MultiRoomTcpHost_RejectsVersionMismatch_WithExpectedCode(byte expectedReason)
    {
        using var manager = new RoomManager(Content, Tables, new TestSessionFactory(), TimeProvider.System, _ => { });
        await using var host = new MultiRoomTcpHost(manager, TimeProvider.System, _ => { });
        host.Bind(0);
        host.Start();

        RoomCreateResult created = manager.Create(new RoomCreateRequest("VersionCheck"));
        Assert.True(created.Succeeded);
        string code = created.Room!.RoomCode;

        ushort proto = ProtocolVersion.Value;
        ushort rules = RulesVersion.Value;
        byte[] hash = Content.ContentHash.ToArray();
        switch (expectedReason)
        {
            case RejectReasons.Protocol:
                proto++;
                break;
            case RejectReasons.Rules:
                rules++;
                break;
            case RejectReasons.Content:
                hash[0] ^= 0xFF;
                break;
        }

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", host.Port);
        var hello = new HelloMessage(
            proto,
            rules,
            hash,
            new byte[HandshakeCodec.PlayerTokenBytes],
            HandshakeRoles.Player,
            code,
            "",
            "Client",
            1,
            VoiceGenders.Female);
        byte[] frame = new byte[FrameCodec.MaxFrameBytes];
        int written = HandshakeCodec.WriteHello(frame, hello);
        await client.GetStream().WriteAsync(frame.AsMemory(0, written));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] header = new byte[4];
        await ReadExactAsync(client.GetStream(), header, cts.Token);
        uint len = BinaryPrimitives.ReadUInt32LittleEndian(header);
        byte[] body = new byte[len];
        await ReadExactAsync(client.GetStream(), body, cts.Token);

        Assert.Equal(FrameTypes.Reject, body[0]);
        Assert.Equal(expectedReason, body[1]);
        Assert.True(RejectReasonTexts.IsVersionMismatch(body[1]));
    }

    [Fact]
    public async Task RoomJoinClient_StopsImmediatelyOnContentReject_DoesNotRetrySecondEndpoint()
    {
        using var manager = new RoomManager(Content, Tables, new TestSessionFactory(), TimeProvider.System, _ => { });
        await using var host = new MultiRoomTcpHost(manager, TimeProvider.System, _ => { });
        host.Bind(0);
        host.Start();

        RoomCreateResult created = manager.Create(new RoomCreateRequest("JoinReject"));
        Assert.True(created.Succeeded);

        byte[] wrongHash = Content.ContentHash.ToArray();
        wrongHash[0] ^= 0x55;
        var ep = new IPEndPoint(IPAddress.Loopback, host.Port);
        var candidate = new RoomCandidate(
            ep,
            created.Room!.RoomCode,
            "JoinReject",
            "Server",
            0,
            4,
            (ushort)host.Port,
            ProtocolVersion.Value,
            RulesVersion.Value,
            Content.ContentHash,
            10,
            false,
            false,
            true,
            string.Empty,
            0)
        {
            EndPoints = [ep, new IPEndPoint(IPAddress.Loopback, host.Port)],
        };

        var joinClient = new RoomJoinClient(new TcpTransport(), TimeProvider.System, wrongHash);
        RoomJoinResult result = await joinClient.JoinAsync(
            candidate,
            new RoomJoinRequest(Name: "Tester", AvatarId: 1),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Rejected, result.Status);
        Assert.Equal(RejectReasons.Content, result.RejectReason);
        Assert.Equal(1, result.Attempts);
        Assert.Null(result.Connection);
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset), token);
            Assert.True(read > 0);
            offset += read;
        }
    }

    private sealed class TestSessionFactory : ISessionHostFactory
    {
        public GameSession Create(
            SessionConfig config,
            ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            ISyncRecorder? recorder,
            string replayId) =>
            NetworkSessionFactory.Create(config, content, tables, seed, recorder, replayId);
    }
}
