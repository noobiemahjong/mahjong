using Mahjong.Core.Protocol;

namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 版本三元组门控：只按协议版本、规则版本与内容哈希判 <c>Compatible</c>，满员/密码/对局中不参与。
/// 三个原因键取 <see cref="RoomTexts"/> 的公开常量（incompatible.protocol / incompatible.rules / incompatible.content），文案映射也在那里。
/// </summary>
internal static class RoomCompatibility
{
    /// <summary>内容哈希长度（字节）；两份哈希都须正好这么长才可能相等。</summary>
    internal const int ContentHashLength = 32;

    /// <summary>判定版本三元组。</summary>
    /// <param name="protocolVersion">应答里的协议版本。</param>
    /// <param name="rulesVersion">应答里的规则版本。</param>
    /// <param name="contentHash">应答里的内容哈希，通常 32 字节。</param>
    /// <param name="expectedContentHash">本地内容哈希；长度不足 32 字节视为不等，不抛异常。</param>
    /// <returns>兼容时返回空串；否则返回 <see cref="RoomTexts.IncompatibleProtocolKey"/>、<see cref="RoomTexts.IncompatibleRulesKey"/> 或 <see cref="RoomTexts.IncompatibleContentKey"/>。</returns>
    internal static string Evaluate(ushort protocolVersion, ushort rulesVersion, ReadOnlySpan<byte> contentHash, ReadOnlySpan<byte> expectedContentHash)
    {
        if (protocolVersion != ProtocolVersion.Value)
        {
            return RoomTexts.IncompatibleProtocolKey;
        }

        if (rulesVersion != RulesVersion.Value)
        {
            return RoomTexts.IncompatibleRulesKey;
        }

        return ContentHashEquals(contentHash, expectedContentHash) ? "" : RoomTexts.IncompatibleContentKey;
    }

    /// <summary>逐字节比较两份内容哈希。</summary>
    /// <param name="left">一份哈希。</param>
    /// <param name="right">另一份哈希。</param>
    /// <returns>长度都为 32 且每个字节相同返回 true；长度不符返回 false。</returns>
    internal static bool ContentHashEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        left.Length == ContentHashLength && right.Length == ContentHashLength && left.SequenceEqual(right);
}
