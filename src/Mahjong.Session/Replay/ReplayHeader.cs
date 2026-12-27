using System.Globalization;
using System.Text;

namespace Mahjong.Session.Replay;

/// <summary>
/// 回放文件头：固定段 60 字节 + 四座变长段 + settings 变长段，单机样例合计 302 字节。
/// 写侧由调用方给全字段（含 <c>createdAtUnixMs</c>，本层不读时钟）；构造与编码前的非法取值抛 <see cref="ArgumentException"/>，
/// 读侧越界抛 <see cref="ReplayFormatException"/>（分类 Truncated）。
/// </summary>
public sealed class ReplayHeader
{
    private readonly ReplaySeatInfo[] _seats;
    private readonly ReplaySettingsEntry[] _settings;

    /// <summary>创建文件头并校验写侧取值；不落盘。</summary>
    /// <param name="protocolVersion">协议版本，取 <c>ProtocolVersion.Value</c>；本层不校验取值。</param>
    /// <param name="rulesVersion">规则版本，取 <c>RulesVersion.Value</c>；本层不校验取值。</param>
    /// <param name="contentHash">内容摘要，必须为 32 字节。</param>
    /// <param name="tickRate">每秒逻辑 tick 数，1–255。</param>
    /// <param name="seed">会话随机种子，仅审计。</param>
    /// <param name="createdAtUnixMs">创建时刻，Unix 毫秒；由调用方提供。</param>
    /// <param name="playerCount">玩家数，必须为 4。</param>
    /// <param name="seats">四座信息；<c>SeatId</c> 必须等于下标，<c>TokenHash</c> 必须为 32 字节。</param>
    /// <param name="settings">最多三键，按 rules、turnTimeoutTicks、responseTimeoutTicks 的固定序，键不重复且未知键不接受。</param>
    /// <exception cref="ArgumentNullException"><paramref name="seats"/> 或 <paramref name="settings"/> 为 null。</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="contentHash"/> 不是 32 字节；<paramref name="tickRate"/> 为 0；<paramref name="playerCount"/> 不是 4；
    /// 座位数不是 4、<c>SeatId</c> 与下标不符、<c>TokenHash</c> 不是 32 字节、名字为 null 或 UTF-8 超过 65535 字节；
    /// settings 超过三键、键为 null、值未知、重复、顺序不符或长度超过 65535 字节。
    /// </exception>
    public ReplayHeader(
        ushort protocolVersion,
        ushort rulesVersion,
        ReadOnlyMemory<byte> contentHash,
        byte tickRate,
        long seed,
        long createdAtUnixMs,
        byte playerCount,
        IReadOnlyList<ReplaySeatInfo> seats,
        IReadOnlyList<ReplaySettingsEntry> settings)
    {
        ValidateWriteArguments(contentHash, tickRate, playerCount, seats, settings);
        ProtocolVersion = protocolVersion;
        RulesVersion = rulesVersion;
        ContentHash = contentHash;
        TickRate = tickRate;
        Seed = seed;
        CreatedAtUnixMs = createdAtUnixMs;
        PlayerCount = playerCount;
        _seats = seats.ToArray();
        _settings = settings.ToArray();
        EncodedLength = ComputeEncodedLength(_seats, _settings);
    }

    private ReplayHeader(
        ushort protocolVersion,
        ushort rulesVersion,
        ReadOnlyMemory<byte> contentHash,
        byte tickRate,
        long seed,
        long createdAtUnixMs,
        byte playerCount,
        ReplaySeatInfo[] seats,
        ReplaySettingsEntry[] settings)
    {
        ProtocolVersion = protocolVersion;
        RulesVersion = rulesVersion;
        ContentHash = contentHash;
        TickRate = tickRate;
        Seed = seed;
        CreatedAtUnixMs = createdAtUnixMs;
        PlayerCount = playerCount;
        _seats = seats;
        _settings = settings;
        EncodedLength = ComputeEncodedLength(_seats, _settings);
    }

    /// <summary>格式版本，恒为 <see cref="ReplayFormat.Version"/>。</summary>
    public ushort FormatVersion => ReplayFormat.Version;

    /// <summary>协议版本。</summary>
    public ushort ProtocolVersion { get; }

    /// <summary>规则版本。</summary>
    public ushort RulesVersion { get; }

    /// <summary>内容摘要，32 字节原始值；相等性由调用方与内容目录比较。</summary>
    public ReadOnlyMemory<byte> ContentHash { get; }

    /// <summary>每秒逻辑 tick 数。</summary>
    public byte TickRate { get; }

    /// <summary>会话随机种子，仅审计用。</summary>
    public long Seed { get; }

    /// <summary>创建时刻，Unix 毫秒。</summary>
    public long CreatedAtUnixMs { get; }

    /// <summary>玩家数。</summary>
    public byte PlayerCount { get; }

    /// <summary>四座信息，顺序即座位号 0–3。</summary>
    public IReadOnlyList<ReplaySeatInfo> Seats => _seats;

    /// <summary>settings 条目，顺序即写入顺序。</summary>
    public IReadOnlyList<ReplaySettingsEntry> Settings => _settings;

    /// <summary>本 Header 编码后的完整字节数；单机样例为 302。</summary>
    public int EncodedLength { get; }

    /// <summary>按 Header 布局编码。</summary>
    /// <returns>新数组，长度等于 <see cref="EncodedLength"/>。</returns>
    public byte[] Encode()
    {
        ReplayBinaryWriter writer = new(EncodedLength);
        WriteTo(writer);
        return writer.ToArray();
    }

    /// <summary>把 Header 写入调用方的缓冲区。</summary>
    /// <param name="writer">写入器；从当前位置追加。</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> 为 null。</exception>
    internal void WriteTo(ReplayBinaryWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBytes(ReplayFormat.MagicBytes);
        writer.WriteUInt16(FormatVersion);
        writer.WriteUInt16(ProtocolVersion);
        writer.WriteUInt16(RulesVersion);
        writer.WriteBytes(ContentHash.Span);
        writer.WriteByte(TickRate);
        writer.WriteInt64(Seed);
        writer.WriteInt64(CreatedAtUnixMs);
        writer.WriteByte(PlayerCount);

        foreach (ReplaySeatInfo seat in _seats)
        {
            writer.WriteByte(seat.SeatId);
            writer.WriteBytes(seat.TokenHash.Span);
            writer.WriteString(seat.Name);
            writer.WriteUInt16(seat.AvatarId);
            writer.WriteByte(seat.IsBot ? (byte)1 : (byte)0);
        }

        writer.WriteUInt16((ushort)_settings.Length);
        foreach (ReplaySettingsEntry entry in _settings)
        {
            writer.WriteString(entry.Key);
            writer.WriteString(entry.Value);
        }
    }

    /// <summary>从字节段解码 Header。</summary>
    /// <param name="data">至少包含完整 Header 的字节段；允许带后续 Body 字节。</param>
    /// <param name="bytesRead">成功时返回 Header 占用的字节数。</param>
    /// <returns>解码后的 Header；不校验 protocolVersion 与 rulesVersion。</returns>
    /// <exception cref="ReplayFormatException">
    /// 字节不足（Kind 为 Truncated）、魔数不是 MJR1（Magic）或 formatVersion 不等于 <see cref="ReplayFormat.Version"/>（FormatVersion）。
    /// </exception>
    public static ReplayHeader Decode(ReadOnlyMemory<byte> data, out int bytesRead)
    {
        ReplayBinaryReader reader = new(data);
        ReplayHeader header = ReadFrom(reader);
        bytesRead = reader.Position;
        return header;
    }

    /// <summary>从读取器当前位置解码 Header。</summary>
    /// <param name="reader">读取器；成功后游标停在 Header 末尾。</param>
    /// <returns>解码后的 Header。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reader"/> 为 null。</exception>
    /// <exception cref="ReplayFormatException">字节不足、魔数不符或 formatVersion 不符。</exception>
    internal static ReplayHeader ReadFrom(ReplayBinaryReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        int magicOffset = reader.Position;
        ReadOnlySpan<byte> magic = reader.ReadSpan(ReplayFormat.MagicSize);
        if (!magic.SequenceEqual(ReplayFormat.MagicBytes))
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.Magic,
                magicOffset,
                expected: ReplayFormat.Magic,
                actual: Convert.ToHexString(magic));
        }

        int versionOffset = reader.Position;
        ushort formatVersion = reader.ReadUInt16();
        if (formatVersion != ReplayFormat.Version)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.UnsupportedVersion,
                versionOffset,
                expected: ReplayFormat.Version.ToString(CultureInfo.InvariantCulture),
                actual: formatVersion.ToString(CultureInfo.InvariantCulture));
        }

        ushort protocolVersion = reader.ReadUInt16();
        ushort rulesVersion = reader.ReadUInt16();
        ReadOnlyMemory<byte> contentHash = reader.ReadMemory(ReplayFormat.ContentHashSize);
        byte tickRate = reader.ReadByte();
        long seed = reader.ReadInt64();
        long createdAtUnixMs = reader.ReadInt64();
        byte playerCount = reader.ReadByte();

        ReplaySeatInfo[] seats = new ReplaySeatInfo[playerCount];
        for (int index = 0; index < playerCount; index++)
        {
            byte seatId = reader.ReadByte();
            ReadOnlyMemory<byte> tokenHash = reader.ReadMemory(ReplayFormat.ContentHashSize);
            string name = reader.ReadString();
            ushort avatarId = reader.ReadUInt16();
            bool isBot = reader.ReadByte() != 0;
            seats[index] = new ReplaySeatInfo(seatId, tokenHash, name, avatarId, isBot);
        }

        ushort settingsCount = reader.ReadUInt16();
        ReplaySettingsEntry[] settings = new ReplaySettingsEntry[settingsCount];
        for (int index = 0; index < settingsCount; index++)
        {
            string key = reader.ReadString();
            string value = reader.ReadString();
            settings[index] = new ReplaySettingsEntry(key, value);
        }

        return new ReplayHeader(protocolVersion, rulesVersion, contentHash, tickRate, seed, createdAtUnixMs, playerCount, seats, settings);
    }

    private static void ValidateWriteArguments(
        ReadOnlyMemory<byte> contentHash,
        byte tickRate,
        byte playerCount,
        IReadOnlyList<ReplaySeatInfo> seats,
        IReadOnlyList<ReplaySettingsEntry> settings)
    {
        ArgumentNullException.ThrowIfNull(seats);
        ArgumentNullException.ThrowIfNull(settings);

        if (contentHash.Length != ReplayFormat.ContentHashSize)
        {
            throw new ArgumentException("contentHash 必须为 32 字节。", nameof(contentHash));
        }

        if (tickRate == 0)
        {
            throw new ArgumentException("tickRate 必须在 1–255。", nameof(tickRate));
        }

        if (playerCount != ReplayFormat.SeatCount)
        {
            throw new ArgumentException("playerCount 必须为 4。", nameof(playerCount));
        }

        if (seats.Count != ReplayFormat.SeatCount)
        {
            throw new ArgumentException("seats 必须为四项。", nameof(seats));
        }

        for (int index = 0; index < seats.Count; index++)
        {
            ReplaySeatInfo seat = seats[index];
            if (seat.SeatId != index)
            {
                throw new ArgumentException("第 " + index + " 座的 seatId 必须等于下标。", nameof(seats));
            }

            if (seat.TokenHash.Length != ReplayFormat.ContentHashSize)
            {
                throw new ArgumentException("第 " + index + " 座的 tokenHash 必须为 32 字节。", nameof(seats));
            }

            if (seat.Name is null)
            {
                throw new ArgumentException("第 " + index + " 座的 name 不能为 null。", nameof(seats));
            }

            if (Encoding.UTF8.GetByteCount(seat.Name) > ReplayFormat.MaxStringByteCount)
            {
                throw new ArgumentException("第 " + index + " 座的 name 超过 65535 字节。", nameof(seats));
            }
        }

        if (settings.Count > ReplayFormat.SettingsKeyCount)
        {
            throw new ArgumentException("settings 最多四个键。", nameof(settings));
        }

        bool[] seen = new bool[ReplayFormat.SettingsKeyCount];
        int previousRank = -1;
        foreach (ReplaySettingsEntry entry in settings)
        {
            if (entry.Key is null)
            {
                throw new ArgumentException("settings 键不能为 null。", nameof(settings));
            }

            if (entry.Value is null)
            {
                throw new ArgumentException("settings 值不能为 null。", nameof(settings));
            }

            int rank = SettingsKeyRank(entry.Key);
            if (rank < 0)
            {
                throw new ArgumentException("settings 出现未知键：" + entry.Key + "。", nameof(settings));
            }

            if (seen[rank])
            {
                throw new ArgumentException("settings 键重复：" + entry.Key + "。", nameof(settings));
            }

            if (rank <= previousRank)
            {
                throw new ArgumentException("settings 键必须按固定序出现。", nameof(settings));
            }

            seen[rank] = true;
            previousRank = rank;

            if (Encoding.UTF8.GetByteCount(entry.Key) > ReplayFormat.MaxStringByteCount
                || Encoding.UTF8.GetByteCount(entry.Value) > ReplayFormat.MaxStringByteCount)
            {
                throw new ArgumentException("settings 的键或值超过 65535 字节。", nameof(settings));
            }
        }
    }

    private static int SettingsKeyRank(string key) => key switch
    {
        ReplayFormat.RulesKey => 0,
        ReplayFormat.TurnTimeoutKey => 1,
        ReplayFormat.ResponseTimeoutKey => 2,
        ReplayFormat.RoundContinueTimeoutKey => 3,
        MatchRulesCodec.JokerModeKey => 4,
        MatchRulesCodec.JokerTypeIdKey => 5,
        MatchRulesCodec.TilePoolKey => 6,
        MatchRulesCodec.TotalRoundsKey => 7,
        MatchRulesCodec.HorseCountKey => 8,
        MatchRulesCodec.BotDifficultyKey => 9,
        ReplayFormat.SeatVoicesKey => 10,
        _ => -1,
    };

    private static int ComputeEncodedLength(ReplaySeatInfo[] seats, ReplaySettingsEntry[] settings)
    {
        int length = ReplayFormat.HeaderFixedSize + ReplayFormat.SettingsCountSize;
        foreach (ReplaySeatInfo seat in seats)
        {
            length += ReplayFormat.SeatFixedSize + Encoding.UTF8.GetByteCount(seat.Name);
        }

        foreach (ReplaySettingsEntry entry in settings)
        {
            length += ReplayFormat.SettingsEntryHeaderSize
                + Encoding.UTF8.GetByteCount(entry.Key)
                + Encoding.UTF8.GetByteCount(entry.Value);
        }

        return length;
    }
}
