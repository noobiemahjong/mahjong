using System.Net;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network.Discovery;
using Xunit;

namespace Mahjong.Tests.Session.Network.Discovery;

/// <summary>
/// 版本门控：协议、规则、内容三个原因键各一例，内容哈希逐字节比较（第 32 字节差也判不等），
/// 满员、有密码、对局中都不参与 <see cref="RoomCandidate.Compatible"/>。
/// </summary>
public sealed class DiscoveryVersionGateTests
{
    /// <summary>应答来源端点。</summary>
    private static readonly IPEndPoint Source = new(IPAddress.Parse("127.0.0.1"), 41000);

    [Fact]
    public void AcceptsMatchingVersionTriple()
    {
        byte[] hash = TestAdvertisement.CreateHash(0x20);

        Assert.Equal("", RoomCompatibility.Evaluate(ProtocolVersion.Value, RulesVersion.Value, hash, hash));
        Assert.True(RoomCompatibility.ContentHashEquals(hash, hash));

        // 键名是稳定标识，改名会让 UI 文案映射失效。
        Assert.Equal("incompatible.protocol", RoomTexts.IncompatibleProtocolKey);
        Assert.Equal("incompatible.rules", RoomTexts.IncompatibleRulesKey);
        Assert.Equal("incompatible.content", RoomTexts.IncompatibleContentKey);
    }

    [Fact]
    public void RejectsProtocolVersionMismatch()
    {
        byte[] hash = TestAdvertisement.CreateHash(0x21);
        Assert.Equal(
            RoomTexts.IncompatibleProtocolKey,
            RoomCompatibility.Evaluate((ushort)(ProtocolVersion.Value + 1), RulesVersion.Value, hash, hash));

        // 三元组全不一致时协议优先。
        Assert.Equal(
            RoomTexts.IncompatibleProtocolKey,
            RoomCompatibility.Evaluate((ushort)(ProtocolVersion.Value + 1), (ushort)(RulesVersion.Value + 1), hash, TestAdvertisement.CreateHash(0x22)));

        RoomCandidate candidate = Parse(new TestAdvertisement
        {
            RoomName = "Protocol Mismatch",
            ProtocolVersion = (ushort)(ProtocolVersion.Value + 1),
            ContentHash = hash,
        }, hash);

        Assert.False(candidate.Compatible);
        Assert.Equal(RoomTexts.IncompatibleProtocolKey, candidate.IncompatibleReasonKey);
        Assert.Equal((ushort)(ProtocolVersion.Value + 1), candidate.ProtocolVersion);
    }

    [Fact]
    public void RejectsRulesVersionMismatch()
    {
        byte[] hash = TestAdvertisement.CreateHash(0x23);
        Assert.Equal(
            RoomTexts.IncompatibleRulesKey,
            RoomCompatibility.Evaluate(ProtocolVersion.Value, (ushort)(RulesVersion.Value + 1), hash, hash));

        RoomCandidate candidate = Parse(new TestAdvertisement
        {
            RoomName = "Rules Mismatch",
            RulesVersion = (ushort)(RulesVersion.Value + 1),
            ContentHash = hash,
        }, hash);

        Assert.False(candidate.Compatible);
        Assert.Equal(RoomTexts.IncompatibleRulesKey, candidate.IncompatibleReasonKey);
        Assert.Equal((ushort)(RulesVersion.Value + 1), candidate.RulesVersion);
    }

    [Fact]
    public void RejectsContentHashDifferingInLastByte()
    {
        byte[] local = TestAdvertisement.CreateHash(0x30);
        byte[] remote = (byte[])local.Clone();
        remote[31] ^= 0x01;

        Assert.False(RoomCompatibility.ContentHashEquals(local, remote));
        Assert.Equal(
            RoomTexts.IncompatibleContentKey,
            RoomCompatibility.Evaluate(ProtocolVersion.Value, RulesVersion.Value, remote, local));

        // 长度不足 32 字节按不等处理，不抛异常。
        Assert.False(RoomCompatibility.ContentHashEquals(local, local.AsSpan(0, 31)));
        Assert.Equal(
            RoomTexts.IncompatibleContentKey,
            RoomCompatibility.Evaluate(ProtocolVersion.Value, RulesVersion.Value, local, local.AsSpan(0, 31)));

        RoomCandidate candidate = Parse(new TestAdvertisement { RoomName = "Content Mismatch", ContentHash = remote }, local);

        Assert.False(candidate.Compatible);
        Assert.Equal(RoomTexts.IncompatibleContentKey, candidate.IncompatibleReasonKey);
        Assert.Equal(remote, candidate.ContentHash.ToArray());
    }

    [Fact]
    public void KeepsCompatibleWhenFullLockedOrPlaying()
    {
        TestAdvertisement advertisement = new()
        {
            RoomName = "Full Locked Playing",
            Players = 4,
            MaxPlayers = 4,
            HasPassword = true,
            IsPlaying = true,
            ContentHash = TestAdvertisement.LocalHash,
        };

        RoomCandidate candidate = Parse(advertisement, TestAdvertisement.LocalHash);

        Assert.True(candidate.Compatible);
        Assert.Equal("", candidate.IncompatibleReasonKey);
        Assert.Equal(advertisement.Players, candidate.Players);
        Assert.Equal(advertisement.MaxPlayers, candidate.MaxPlayers);
        Assert.True(candidate.HasPassword);
        Assert.True(candidate.IsPlaying);
    }

    private static RoomCandidate Parse(IRoomAdvertisement advertisement, byte[] expectedContentHash)
    {
        byte[] payload = DiscoveryMessage.EncodeResponse(0x5A5A5A5Au, advertisement);
        Assert.True(
            DiscoveryMessage.TryParseResponse(payload, Source, 0L, expectedContentHash, out uint nonce, out RoomCandidate? candidate),
            "合法应答必须能解析。");
        Assert.Equal(0x5A5A5A5Au, nonce);
        Assert.NotNull(candidate);

        // v2 应答里的 roomId 逐字节透传，且解析路径给出非空端点集合。
        Assert.Equal(advertisement.RoomId.ToArray(), candidate!.RoomId.ToArray());
        Assert.Equal(new[] { Source }, candidate.EndPoints);
        return candidate;
    }
}
