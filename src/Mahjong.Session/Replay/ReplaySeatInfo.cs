namespace Mahjong.Session.Replay;

/// <summary>回放头部的一座：座位号、令牌摘要、显示名、头像编号与 Bot 标记。</summary>
/// <param name="SeatId">座位号 0–3；写入时要求等于该座在 Header 座位列表中的下标。</param>
/// <param name="TokenHash">32 字节令牌摘要；单机为全 0。</param>
/// <param name="Name">显示名，UTF-8 编码后不超过 65535 字节；单机为七字节名。</param>
/// <param name="AvatarId">头像编号；单机为 0。</param>
/// <param name="IsBot">是否为 Bot 座位；单机四 Bot 局四座全为 <c>true</c>。</param>
/// <remarks>记录相等性对 <c>TokenHash</c> 按内存标识比较，不逐字节比较内容。</remarks>
public readonly record struct ReplaySeatInfo(
    byte SeatId,
    ReadOnlyMemory<byte> TokenHash,
    string Name,
    ushort AvatarId,
    bool IsBot);
