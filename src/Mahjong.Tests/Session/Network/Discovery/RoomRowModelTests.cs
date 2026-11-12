using System.Net;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network.Discovery;
using Xunit;

namespace Mahjong.Tests.Session.Network.Discovery;

/// <summary>
/// 行模型：可加入判定与状态文案；文案只来自 <see cref="RoomTexts"/>，
/// 优先级为「不兼容 → 对局中 → 已满 → 需要密码」，都不命中时为空串。
/// </summary>
public sealed class RoomRowModelTests
{
    /// <summary>候选的来源端点。</summary>
    private static readonly IPEndPoint Source = new(IPAddress.Parse("127.0.0.1"), 41000);

    [Fact]
    public void CompatibleRoomIsJoinableWithoutStatusText()
    {
        RoomRowModel row = RoomRowModel.FromCandidate(Candidate());

        Assert.True(row.CanJoin);
        Assert.Equal("", row.StatusText);
        Assert.Equal("Room One", row.RoomName);
        Assert.Equal("Host One", row.HostName);
        Assert.Equal((byte)1, row.Players);
        Assert.Equal((byte)4, row.MaxPlayers);
        Assert.Equal((ushort)ProtocolVersion.Value, row.ProtocolVersion);
        Assert.Equal((ushort)RulesVersion.Value, row.RulesVersion);
        Assert.False(row.HasPassword);
        Assert.False(row.IsPlaying);
    }

    [Fact]
    public void IncompatibleRoomsShowReasonAndDisableJoin()
    {
        (string Key, string Text)[] cases =
        [
            (RoomTexts.IncompatibleProtocolKey, "协议版本不一致，无法加入"),
            (RoomTexts.IncompatibleRulesKey, "规则版本不一致，无法加入"),
            (RoomTexts.IncompatibleContentKey, "内容版本不一致，无法加入"),
        ];

        Assert.Equal(3, cases.Length);
        foreach ((string key, string text) in cases)
        {
            RoomRowModel row = RoomRowModel.FromCandidate(Candidate(compatible: false, reasonKey: key));

            Assert.False(row.CanJoin);
            Assert.Equal(RoomTexts.For(key), row.StatusText);
            Assert.Equal(text, row.StatusText);
            Assert.NotEqual("", row.StatusText);
        }
    }

    [Fact]
    public void FullRoomIsNotJoinable()
    {
        RoomRowModel row = RoomRowModel.FromCandidate(Candidate(players: 4, maxPlayers: 4));

        Assert.False(row.CanJoin);
        Assert.Equal(RoomTexts.For(RoomTexts.StatusFullKey), row.StatusText);
        Assert.Equal("房间已满", row.StatusText);
    }

    [Fact]
    public void PasswordRoomIsNotJoinable()
    {
        RoomRowModel row = RoomRowModel.FromCandidate(Candidate(hasPassword: true));

        Assert.False(row.CanJoin);
        Assert.Equal(RoomTexts.For(RoomTexts.StatusPasswordKey), row.StatusText);
        Assert.Equal("需要密码", row.StatusText);
    }

    [Fact]
    public void PlayingRoomIsNotJoinable()
    {
        RoomRowModel row = RoomRowModel.FromCandidate(Candidate(isPlaying: true));

        Assert.False(row.CanJoin);
        Assert.Equal(RoomTexts.For(RoomTexts.StatusPlayingKey), row.StatusText);
        Assert.Equal("对局进行中", row.StatusText);
    }

    [Fact]
    public void StatusPrefersIncompatibleThenPlayingThenFullThenPassword()
    {
        RoomRowModel incompatible = RoomRowModel.FromCandidate(Candidate(
            players: 4,
            maxPlayers: 4,
            hasPassword: true,
            isPlaying: true,
            compatible: false,
            reasonKey: RoomTexts.IncompatibleProtocolKey));
        Assert.Equal(RoomTexts.For(RoomTexts.IncompatibleProtocolKey), incompatible.StatusText);

        RoomRowModel playing = RoomRowModel.FromCandidate(Candidate(players: 4, maxPlayers: 4, hasPassword: true, isPlaying: true));
        Assert.Equal(RoomTexts.For(RoomTexts.StatusPlayingKey), playing.StatusText);

        RoomRowModel full = RoomRowModel.FromCandidate(Candidate(players: 4, maxPlayers: 4, hasPassword: true));
        Assert.Equal(RoomTexts.For(RoomTexts.StatusFullKey), full.StatusText);

        RoomRowModel password = RoomRowModel.FromCandidate(Candidate(hasPassword: true));
        Assert.Equal(RoomTexts.For(RoomTexts.StatusPasswordKey), password.StatusText);
    }

    [Fact]
    public void NullCandidateIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => RoomRowModel.FromCandidate(null!));
    }

    private static RoomCandidate Candidate(
        byte players = 1,
        byte maxPlayers = 4,
        bool hasPassword = false,
        bool isPlaying = false,
        bool compatible = true,
        string reasonKey = "",
        string roomName = "Room One",
        string hostName = "Host One") =>
        new(
            Source,
            "",
            roomName,
            hostName,
            players,
            maxPlayers,
            (ushort)42000,
            ProtocolVersion.Value,
            RulesVersion.Value,
            TestAdvertisement.LocalHash,
            30,
            hasPassword,
            isPlaying,
            compatible,
            reasonKey,
            0L)
        {
            RoomId = TestAdvertisement.CreateRoomId(0x5A),
            EndPoints = new[] { Source },
        };
}
