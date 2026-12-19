using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Rules;

/// <summary>
/// T-5 判据 C7：多张翻马规则（默认 horseCount = 4）、庄家起数四方位映射、多张中马线性叠加、
/// 牌墙不足截断、horseCount = 0 关闭与流局不翻马。
/// </summary>
public sealed class MultiHorseRuleTests
{
    private static readonly Lazy<TableCatalog> TablesHolder =
        new(() => TableCatalog.Load(RepoPaths.TablesDirectory));

    private static TableCatalog Tables => TablesHolder.Value;

    [Fact]
    public void RealContent_HasHorseCountFourAndHorseBonusOne()
    {
        ContentCatalog content = ContentCatalog.Load(RepoPaths.ContentDirectory);
        Assert.Equal(1, content.Variants.HorseBonus);
        Assert.Equal(4, content.Variants.HorseCount);
    }

    [Theory]
    [InlineData(0, SuitType.Character, 1, 0)]
    [InlineData(0, SuitType.Character, 5, 0)]
    [InlineData(0, SuitType.Character, 9, 0)]
    [InlineData(0, SuitType.Wind, 1, 0)]
    [InlineData(0, SuitType.Dragon, 1, 0)]
    [InlineData(0, SuitType.Dot, 2, 1)]
    [InlineData(0, SuitType.Bamboo, 6, 1)]
    [InlineData(0, SuitType.Wind, 2, 1)]
    [InlineData(0, SuitType.Dragon, 2, 1)]
    [InlineData(0, SuitType.Character, 3, 2)]
    [InlineData(0, SuitType.Dot, 7, 2)]
    [InlineData(0, SuitType.Wind, 3, 2)]
    [InlineData(0, SuitType.Dragon, 3, 2)]
    [InlineData(0, SuitType.Bamboo, 4, 3)]
    [InlineData(0, SuitType.Character, 8, 3)]
    [InlineData(0, SuitType.Wind, 4, 3)]
    [InlineData(2, SuitType.Character, 1, 2)]
    [InlineData(2, SuitType.Character, 2, 3)]
    [InlineData(2, SuitType.Character, 3, 0)]
    [InlineData(2, SuitType.Character, 4, 1)]
    public void BankerRelativeRankMapping_MatchesExpectedSeat(byte banker, SuitType suit, byte rank, byte expectedSeat)
    {
        TileType type = new(0, suit, rank);
        byte horseSeat = (byte)((banker + (type.Rank - 1)) % GameState.PlayerCount);
        Assert.Equal(expectedSeat, horseSeat);
    }

    [Fact]
    public void MultipleHorseHits_StackLinearlyOnWinnerAndPayers()
    {
        byte banker = 0;
        var scores = new ScoreManager();
        scores.ApplySelfDrawn(banker, hasJoker: true, sevenPairs: false, kongUpFlower: false);
        scores.ApplyHorseBonus(banker, 1);
        scores.ApplyHorseBonus(banker, 1);
        Assert.Equal(ScoreActionType.HorseWinner, scores.RoundActionType & ScoreActionType.HorseWinner);
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            Assert.Equal(seat == banker ? 12 : -4, scores.RoundDelta[seat]);
        }
    }

    [Fact]
    public void WallShorterThanHorseCount_RevealsOnlyRemainingTiles()
    {
        ContentCatalog content = LoadCustomContent(horseBonus: 1, horseCount: 4);
        var state = new GameState();
        state.Deal(new Pcg32(42), bankerSeat: 0);
        while (state.Wall.Count > 2)
        {
            state.Wall.RemoveAt(state.Wall.Count - 1);
        }

        int revealed = 0;
        for (int i = 0; i < content.Variants.HorseCount; i++)
        {
            if (!state.TryRevealHorse(out _))
            {
                break;
            }

            revealed++;
        }

        Assert.Equal(2, revealed);
        Assert.Equal(2, state.Revealed.Count);
        Assert.True(state.IsWallEmpty);
    }

    [Fact]
    public void HorseCountZero_DisablesHorseReveal()
    {
        ContentCatalog content = LoadCustomContent(horseBonus: 1, horseCount: 0);
        Assert.Equal(0, content.Variants.HorseCount);
        Assert.Equal(1, content.Variants.HorseBonus);

        var sink = new RecordingHorseSink();
        GameSession session = LocalSessionFactory.CreateFourBots(content, Tables, seed: 20261031UL, presentation: sink);
        session.Start();
        for (int i = 0; i < 20_000 && !session.IsGameOver; i++)
        {
            session.Step(session.Tick + 1);
        }

        Assert.True(session.IsGameOver);
        Assert.Empty(sink.Horses);
    }

    [Fact]
    public void OmittedHorseCount_DefaultsToOneWhenHorseBonusPositive()
    {
        ContentCatalog content = LoadCustomContent(horseBonus: 1, horseCount: null);
        Assert.Equal(1, content.Variants.HorseCount);
    }

    [Fact]
    public void NegativeHorseCount_ThrowsContentLoadException()
    {
        Assert.Throws<ContentLoadException>(() => LoadCustomContent(horseBonus: 1, horseCount: -1));
    }

    private static ContentCatalog LoadCustomContent(int horseBonus, int? horseCount)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "mahjong-horse-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, "tables"));
            foreach (string name in new[] { "tiles.json", "suits.json", "skills.json" })
            {
                File.Copy(Path.Combine(RepoPaths.ContentDirectory, name), Path.Combine(tempDir, name));
            }

            foreach (string file in Directory.GetFiles(RepoPaths.TablesDirectory))
            {
                File.Copy(file, Path.Combine(tempDir, "tables", Path.GetFileName(file)));
            }

            string horseCountJson = horseCount is int hc ? $", \"horseCount\": {hc}" : string.Empty;
            string rulesJson =
                $$"""
                {
                  "version": 1,
                  "joker": { "mode": "FixedType", "typeId": 31 },
                  "variants": {
                    "dealerStreakBonus": [0, 1, 2, 3],
                    "followingBanker": 1,
                    "horseBonus": {{horseBonus}}{{horseCountJson}},
                    "robbingKong": true,
                    "kongFlowerContract": true,
                    "twelveCardsContract": true
                  }
                }
                """;
            File.WriteAllText(Path.Combine(tempDir, "rules.json"), rulesJson);

            string[] relPaths =
            [
                "rules.json",
                "skills.json",
                "suits.json",
                "tables/ai_dictionary_dragon.bytes",
                "tables/ai_dictionary_normal.bytes",
                "tables/ai_dictionary_wind.bytes",
                "tables/dictionary_dragon.bytes",
                "tables/dictionary_normal.bytes",
                "tables/dictionary_wind.bytes",
                "tiles.json",
            ];
            Array.Sort(relPaths, StringComparer.Ordinal);
            var sb = new System.Text.StringBuilder("v1\n");
            var entries = new List<string>();
            foreach (string rel in relPaths)
            {
                byte[] bytes = File.ReadAllBytes(Path.Combine(tempDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                string hex = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
                sb.Append(rel).Append('=').Append(hex).Append('\n');
                entries.Add($"    \"{rel}\": \"{hex}\"");
            }

            string contentHash = Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString())));
            string manifest = "{\n  \"version\": 1,\n  \"files\": {\n"
                + string.Join(",\n", entries)
                + "\n  },\n  \"contentHash\": \"" + contentHash + "\"\n}\n";
            File.WriteAllText(Path.Combine(tempDir, "manifest.json"), manifest);
            return ContentCatalog.Load(tempDir);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class RecordingHorseSink : IPresentationSink
    {
        public List<(byte Seat, Tile Tile)> Horses { get; } = [];

        public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak)
        {
        }

        public void OnDealt(byte seat, IReadOnlyList<Tile> tiles)
        {
        }

        public void OnTurnStarted(byte seat, long deadlineTick)
        {
        }

        public void OnDrew(byte seat, Tile tile, ushort wallCount)
        {
        }

        public void OnDiscarded(byte seat, int slot, Tile tile)
        {
        }

        public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
        {
        }

        public void OnHorseRevealed(byte horseSeat, Tile tile) => Horses.Add((horseSeat, tile));

        public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles)
        {
        }

        public void OnRoundEnded(RoundResult result)
        {
        }

        public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId)
        {
        }

        public void OnSeatStateChanged(byte seat, SeatState state)
        {
        }
    }
}
