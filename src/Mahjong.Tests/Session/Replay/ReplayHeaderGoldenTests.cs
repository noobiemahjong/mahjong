using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Mahjong.Core.Protocol;
using Mahjong.Session.Replay;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 单机回放 Header 的逐字节金标：302B = 固定段 60B + 四座 180B + settings 62B。
/// 期望字节按小端、按契约字段顺序紧排手算，不调用 <see cref="ReplayHeader.Encode"/> 生成，
/// 也不用内容目录、时钟或随机源；<c>nameLen</c> 固定 7（玩家1–玩家4）。
/// </summary>
public sealed class ReplayHeaderGoldenTests
{
    /// <summary>单机 Header 字节数，即 Body 起点。</summary>
    private const int HeaderSize = 302;

    /// <summary>固定段 60B = magic 4 + formatVersion 2 + protocolVersion 2 + rulesVersion 2 + contentHash 32 + tickRate 1 + seed 8 + createdAtUnixMs 8 + playerCount 1。</summary>
    private const int FixedSize = 4 + 2 + 2 + 2 + 32 + 1 + 8 + 8 + 1;

    /// <summary>四座 180B = 4 × (seatId 1 + tokenHash 32 + nameLen 2 + name 7 + avatarId 2 + isBot 1)。</summary>
    private const int SeatsSize = 4 * (1 + 32 + 2 + 7 + 2 + 1);

    /// <summary>settings 62B = 计数 2 + (4+5+1) + (4+16+3) + (4+20+3)。</summary>
    private const int SettingsSize = 2 + (4 + 5 + 1) + (4 + 16 + 3) + (4 + 20 + 3);

    [Fact]
    public void SinglePlayerHeader_EncodesExactly302HandComputedBytes()
    {
        ReplayHeader header = ReplayTestData.Header();

        byte[] encoded = header.Encode();

        Assert.Equal(HeaderSize, encoded.Length);
        Assert.Equal(HeaderSize, header.EncodedLength);
        Assert.Equal(GoldenHeader(), encoded);
    }

    [Fact]
    public void HeaderSegments_Are60Fixed180SeatsAnd62Settings()
    {
        byte[] encoded = ReplayTestData.Header().Encode();

        Assert.Equal(60, FixedSize);
        Assert.Equal(180, SeatsSize);
        Assert.Equal(62, SettingsSize);
        Assert.Equal(HeaderSize, FixedSize + SeatsSize + SettingsSize);

        // 0..59 固定段，60..239 四座，240..301 settings。
        for (byte seat = 0; seat < ReplayFormat.SeatCount; seat++)
        {
            int seatOffset = FixedSize + (seat * 45);
            Assert.Equal(seat, encoded[seatOffset]);
            Assert.Equal(0x07, BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(seatOffset + 33, 2)));
            Assert.Equal(
                "玩家" + (seat + 1).ToString(CultureInfo.InvariantCulture),
                Encoding.UTF8.GetString(encoded, seatOffset + 35, 7));
            Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(seatOffset + 42, 2)));
            Assert.Equal(0x01, encoded[seatOffset + 44]);
        }

        Assert.Equal(0x03, BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(FixedSize + SeatsSize, 2)));
        Assert.Equal(HeaderSize, FixedSize + SeatsSize + SettingsSize);
    }

    [Fact]
    public void Settings_Encode62BytesInRulesTurnResponseOrder()
    {
        byte[] encoded = ReplayTestData.Header().Encode();
        int offset = FixedSize + SeatsSize;

        Assert.Equal(0x03, BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(offset, 2)));
        offset += 2;

        List<(string Key, string Value)> entries = [];
        for (int index = 0; index < 3; index++)
        {
            int keyLength = BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(offset, 2));
            offset += 2;
            string key = Encoding.UTF8.GetString(encoded, offset, keyLength);
            offset += keyLength;

            int valueLength = BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(offset, 2));
            offset += 2;
            string value = Encoding.UTF8.GetString(encoded, offset, valueLength);
            offset += valueLength;

            entries.Add((key, value));
        }

        Assert.Equal(SettingsSize, offset - (FixedSize + SeatsSize));
        Assert.Equal(HeaderSize, offset);
        Assert.Equal(
            new (string Key, string Value)[]
            {
                ("rules", RulesVersion.Value.ToString(CultureInfo.InvariantCulture)),
                ("turnTimeoutTicks", "600"),
                ("responseTimeoutTicks", "150"),
            },
            entries);
    }

    [Fact]
    public void HeaderConstants_ComeFromFormatProtocolAndRulesVersions()
    {
        byte[] encoded = ReplayTestData.Header().Encode();

        Assert.Equal(ReplayFormat.Magic, Encoding.ASCII.GetString(encoded, 0, 4));
        Assert.Equal(2, ReplayFormat.Version);
        Assert.Equal(ReplayFormat.Version, BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(4, 2)));
        Assert.Equal(ProtocolVersion.Value, BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(6, 2)));
        Assert.Equal(RulesVersion.Value, BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(8, 2)));
    }

    [Fact]
    public void Header_DecodesBackToTheSameFieldsAndBytes()
    {
        byte[] golden = GoldenHeader();

        ReplayHeader decoded = ReplayHeader.Decode(golden, out int bytesRead);

        Assert.Equal(HeaderSize, bytesRead);
        Assert.Equal(ReplayFormat.Version, decoded.FormatVersion);
        Assert.Equal(ProtocolVersion.Value, decoded.ProtocolVersion);
        Assert.Equal(RulesVersion.Value, decoded.RulesVersion);
        Assert.Equal(0x0A, decoded.TickRate);
        Assert.Equal(42, decoded.Seed);
        Assert.Equal(1_700_000_000_000, decoded.CreatedAtUnixMs);
        Assert.Equal(4, decoded.PlayerCount);
        Assert.Equal(ReplayTestData.ContentHash(), decoded.ContentHash.ToArray());
        Assert.Equal(4, decoded.Seats.Count);
        Assert.Equal("玩家1", decoded.Seats[0].Name);
        Assert.Equal("玩家4", decoded.Seats[3].Name);
        Assert.All(decoded.Seats, seat => Assert.True(seat.IsBot));
        Assert.Equal(
            new[] { "rules", "turnTimeoutTicks", "responseTimeoutTicks" },
            decoded.Settings.Select(entry => entry.Key));
        Assert.Equal(HeaderSize, decoded.EncodedLength);
        Assert.Equal(golden, decoded.Encode());
    }

    [Theory]
    [InlineData("unknownKey")]
    [InlineData("turnTimeoutTicks")]
    [InlineData("responseTimeoutTicks")]
    public void Header_RejectsFourthKeyAndOutOfContractKeys(string key)
    {
        ReplaySettingsEntry[] settings =
        [
            .. ReplayTestData.Settings(),
            new ReplaySettingsEntry(key, "1"),
        ];

        Assert.Throws<ArgumentException>(() => Build(settings));
    }

    [Fact]
    public void Header_RejectsDuplicateSettingsKey()
    {
        ReplaySettingsEntry[] settings =
        [
            new ReplaySettingsEntry(ReplayFormat.RulesKey, "2"),
            new ReplaySettingsEntry(ReplayFormat.RulesKey, "2"),
        ];

        Assert.Throws<ArgumentException>(() => Build(settings));
    }

    [Fact]
    public void Header_RejectsOutOfOrderSettingsKeys()
    {
        ReplaySettingsEntry[] settings =
        [
            new ReplaySettingsEntry(ReplayFormat.TurnTimeoutKey, "600"),
            new ReplaySettingsEntry(ReplayFormat.RulesKey, "2"),
            new ReplaySettingsEntry(ReplayFormat.ResponseTimeoutKey, "150"),
        ];

        Assert.Throws<ArgumentException>(() => Build(settings));
    }

    [Fact]
    public void Header_RejectsOutOfRangeWriteArguments()
    {
        Assert.Throws<ArgumentException>(() => Build(ReplayTestData.Settings(), tickRate: 0));
        Assert.Throws<ArgumentException>(() => Build(ReplayTestData.Settings(), playerCount: 3));
        Assert.Throws<ArgumentException>(() => Build(ReplayTestData.Settings(), contentHash: new byte[31]));

        ReplaySeatInfo[] threeSeats = [ReplayTestData.Seats()[0], ReplayTestData.Seats()[1], ReplayTestData.Seats()[2]];
        Assert.Throws<ArgumentException>(() => Build(ReplayTestData.Settings(), seats: threeSeats));

        ReplaySeatInfo[] wrongSeatId = ReplayTestData.Seats();
        wrongSeatId[0] = new ReplaySeatInfo(1, new byte[32], "玩家1", 0, true);
        Assert.Throws<ArgumentException>(() => Build(ReplayTestData.Settings(), seats: wrongSeatId));

        Assert.Throws<ArgumentNullException>(() => new ReplayHeader(
            ProtocolVersion.Value,
            RulesVersion.Value,
            ReplayTestData.ContentHash(),
            ReplayTestData.DefaultTickRate,
            ReplayTestData.DefaultSeed,
            ReplayTestData.DefaultCreatedAtUnixMs,
            ReplayFormat.SeatCount,
            null!,
            ReplayTestData.Settings()));
        Assert.Throws<ArgumentNullException>(() => new ReplayHeader(
            ProtocolVersion.Value,
            RulesVersion.Value,
            ReplayTestData.ContentHash(),
            ReplayTestData.DefaultTickRate,
            ReplayTestData.DefaultSeed,
            ReplayTestData.DefaultCreatedAtUnixMs,
            ReplayFormat.SeatCount,
            ReplayTestData.Seats(),
            null!));
    }

    [Fact]
    public void Header_RoundTripsSeatVoicesSetting()
    {
        ReplaySettingsEntry[] settings =
        [
            .. ReplayTestData.Settings(),
            new ReplaySettingsEntry(
                ReplayFormat.SeatVoicesKey,
                ReplayFormat.FormatSeatVoices(["male", "female", "MALE", "female"])),
        ];

        ReplayHeader encoded = Build(settings);
        byte[] bytes = encoded.Encode();
        ReplayHeader decoded = ReplayHeader.Decode(bytes, out int bytesRead);

        Assert.Equal(bytes.Length, bytesRead);
        Assert.True(ReplayFormat.TryParseSeatVoices(decoded.Settings, out string[] parsed));
        Assert.Equal(["male", "female", "male", "female"], parsed);
        Assert.Equal(
            ["male", "female", "male", "female"],
            ReplayFormat.ResolveSeatVoices(decoded, localVoiceGender: "female"));
    }

    [Fact]
    public void ResolveSeatVoices_FallsBackForLegacyHeaders()
    {
        ReplaySeatInfo[] singleHumanSeats =
        [
            new(0, new byte[32], "张三", 1, IsBot: false),
            new(1, new byte[32], "电脑1", 2, IsBot: true),
            new(2, new byte[32], "电脑2", 3, IsBot: true),
            new(3, new byte[32], "电脑3", 4, IsBot: true),
        ];
        ReplayHeader singleHuman = Build(ReplayTestData.Settings(), seats: singleHumanSeats);
        Assert.Equal(
            ["male", "male", "female", "male"],
            ReplayFormat.ResolveSeatVoices(singleHuman, localVoiceGender: "male"));

        ReplaySeatInfo[] multiHumanSeats =
        [
            new(0, new byte[32], "甲", 1, IsBot: false),
            new(1, new byte[32], "乙", 2, IsBot: false),
            new(2, new byte[32], "电脑1", 3, IsBot: true),
            new(3, new byte[32], "电脑2", 4, IsBot: true),
        ];
        ReplayHeader multiHuman = Build(ReplayTestData.Settings(), seats: multiHumanSeats);
        Assert.Equal(
            ["male", "male", "female", "male"],
            ReplayFormat.ResolveSeatVoices(multiHuman, localVoiceGender: "male", localPlayerName: "甲"));

        ReplayHeader allBots = Build(ReplayTestData.Settings());
        Assert.Equal(
            ["female", "male", "female", "male"],
            ReplayFormat.ResolveSeatVoices(allBots, localVoiceGender: "male"));
    }

    private static ReplayHeader Build(
        IReadOnlyList<ReplaySettingsEntry>? settings,
        byte tickRate = ReplayTestData.DefaultTickRate,
        byte playerCount = ReplayFormat.SeatCount,
        byte[]? contentHash = null,
        IReadOnlyList<ReplaySeatInfo>? seats = null) =>
        new(
            ProtocolVersion.Value,
            RulesVersion.Value,
            contentHash ?? ReplayTestData.ContentHash(),
            tickRate,
            ReplayTestData.DefaultSeed,
            ReplayTestData.DefaultCreatedAtUnixMs,
            playerCount,
            seats ?? ReplayTestData.Seats(),
            settings!);

    /// <summary>
    /// 手算的单机 302B 金标：全部小端、字符串 UTF-8 + u16 长度前缀、座序 0–3。
    /// 内容摘要取固定图案 0x40–0x5f（Header 层只存不比对），创建时刻取 1_700_000_000_000。
    /// </summary>
    private static byte[] GoldenHeader()
    {
        List<byte> bytes = [];

        // 固定段 60B。
        bytes.AddRange([0x4D, 0x4A, 0x52, 0x31]);                                   // magic "MJR1"
        bytes.AddRange([0x02, 0x00]);                                               // formatVersion 2
        bytes.AddRange([0x05, 0x00]);                                               // protocolVersion 5
        bytes.AddRange([0x07, 0x00]);                                               // rulesVersion 7
        for (int index = 0; index < 32; index++)
        {
            bytes.Add((byte)(0x40 + index));                                        // contentHash 0x40–0x5f
        }

        bytes.Add(0x0A);                                                            // tickRate 10
        bytes.AddRange([0x2A, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);           // seed 42
        bytes.AddRange([0x00, 0x68, 0xE5, 0xCF, 0x8B, 0x01, 0x00, 0x00]);           // createdAtUnixMs 1700000000000
        bytes.Add(0x04);                                                            // playerCount 4

        // 四座各 45B（seatId + tokenHash + nameLen 7 + 玩家N + avatarId 0 + isBot 1），合计 180B。
        for (byte seat = 0; seat < 4; seat++)
        {
            bytes.Add(seat);                                                        // seatId
            bytes.AddRange(new byte[32]);                                           // tokenHash 全 0
            bytes.AddRange([0x07, 0x00]);                                           // nameLen 7
            bytes.AddRange([0xE7, 0x8E, 0xA9, 0xE5, 0xAE, 0xB6, (byte)('1' + seat)]); // 玩家1–玩家4
            bytes.AddRange([0x00, 0x00]);                                           // avatarId 0
            bytes.Add(0x01);                                                        // isBot
        }

        // settings 62B：计数 2 + rules 10 + turnTimeoutTicks 23 + responseTimeoutTicks 27。
        bytes.AddRange([0x03, 0x00]);                                               // settingsCount 3
        bytes.AddRange([0x05, 0x00]);                                               // keyLen 5
        bytes.AddRange([0x72, 0x75, 0x6C, 0x65, 0x73]);                             // "rules"
        bytes.AddRange([0x01, 0x00, 0x37]);                                         // "7"
        bytes.AddRange([0x10, 0x00]);                                               // keyLen 16
        bytes.AddRange([0x74, 0x75, 0x72, 0x6E, 0x54, 0x69, 0x6D, 0x65]);           // "turnTime"
        bytes.AddRange([0x6F, 0x75, 0x74, 0x54, 0x69, 0x63, 0x6B, 0x73]);           // "outTicks"
        bytes.AddRange([0x03, 0x00, 0x36, 0x30, 0x30]);                             // "600"
        bytes.AddRange([0x14, 0x00]);                                               // keyLen 20
        bytes.AddRange([0x72, 0x65, 0x73, 0x70, 0x6F, 0x6E, 0x73, 0x65, 0x54]);     // "responseT"
        bytes.AddRange([0x69, 0x6D, 0x65, 0x6F, 0x75, 0x74, 0x54, 0x69, 0x63, 0x6B]); // "imeoutTick"
        bytes.AddRange([0x73]);                                                     // "s"
        bytes.AddRange([0x03, 0x00, 0x31, 0x35, 0x30]);                             // "150"

        return [.. bytes];
    }
}
