using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;
using Mahjong.Session.Settings;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Content;

/// <summary>客户端设置读写、规范化与 83 条音轨路径映射；不引用 Godot。</summary>
public sealed class ClientSettingsAndAudioMapTests
{
    private static readonly string[] Genders = ["female", "male"];

    private static string TempFile() =>
        Path.Combine(Path.GetTempPath(), "mahjong-settings-" + Guid.NewGuid().ToString("N"), "settings.json");

    [Fact]
    public void SettingsRoundTrip_PreservesAllFieldsAndNormalizesInvalidValues()
    {
        string path = TempFile();
        var original = new ClientSettingsData(false, false, 0.25f, 0.5f, "male", "小明", 7);
        Assert.True(ClientSettingsStore.Save(path, original));
        Assert.Equal(original, ClientSettingsStore.Load(path));

        var dirty = new ClientSettingsData(true, true, 3f, -1f, "robot", "  " + new string('名', 40) + "  ", 99);
        Assert.True(ClientSettingsStore.Save(path, dirty));
        var loaded = ClientSettingsStore.Load(path);
        Assert.Equal(1f, loaded.MasterVolume);
        Assert.Equal(0f, loaded.SfxVolume);
        Assert.Equal("female", loaded.VoiceGender);
        Assert.Equal(new string('名', 16), loaded.PlayerName);
        Assert.Equal((ushort)1, loaded.AvatarId);

        Assert.Equal("玩家", new ClientSettingsData(PlayerName: "   ").Normalize().PlayerName);
        Assert.Equal((ushort)1, new ClientSettingsData(AvatarId: 0).Normalize().AvatarId);
        Assert.Equal((ushort)18, new ClientSettingsData(AvatarId: 18).Normalize().AvatarId);
        Assert.Equal(0.8f, new ClientSettingsData(MasterVolume: float.NaN).Normalize().MasterVolume);
        Assert.Equal((byte)BotDifficulty.Normal, new ClientSettingsData(MatchBotDifficulty: 99).Normalize().MatchBotDifficulty);

        MatchRules hardRules = MatchRules.Default with { BotDifficulty = BotDifficulty.Hard };
        ClientSettingsData withHard = new ClientSettingsData().WithMatchRules(hardRules);
        Assert.True(ClientSettingsStore.Save(path, withHard));
        Assert.Equal(BotDifficulty.Hard, ClientSettingsStore.Load(path).ToMatchRules().BotDifficulty);

        // 旧 settings.json 缺失 matchBotDifficulty 时默认回退 Normal。
        File.WriteAllText(path, "{\"playerName\":\"旧玩家\"}");
        Assert.Equal(BotDifficulty.Normal, ClientSettingsStore.Load(path).ToMatchRules().BotDifficulty);
    }

    [Fact]
    public void SettingsCorruptJson_FallsBackToDefaultsWithoutThrowing()
    {
        var logs = new List<string>();
        string missing = TempFile();
        Assert.Equal(new ClientSettingsData(), ClientSettingsStore.Load(missing, logs.Add));
        Assert.Single(logs);

        string corrupt = TempFile();
        Directory.CreateDirectory(Path.GetDirectoryName(corrupt)!);
        foreach (string body in new[] { "{ not json", "", "null", "{\"masterVolume\":\"loud\"}", "[1,2]" })
        {
            File.WriteAllText(corrupt, body);
            logs.Clear();
            Assert.Equal(new ClientSettingsData(), ClientSettingsStore.Load(corrupt, logs.Add));
            Assert.Single(logs);
        }
    }

    [Fact]
    public void AudioVoicePaths_CoverAll34TilesAnd3SkillsForBothGenders()
    {
        var paths = new List<string>();
        paths.AddRange(Enum.GetValues<BgmKind>().Select(AudioPaths.Bgm));
        paths.AddRange(Enum.GetValues<SfxKind>().Select(AudioPaths.Sfx));
        foreach (string gender in Genders)
        {
            for (int index = 1; index <= AudioPaths.TileVoiceCount; index++)
            {
                paths.Add(AudioPaths.TileVoice(gender, index));
            }

            paths.AddRange(Enum.GetValues<SkillVoiceKind>().Select(k => AudioPaths.SkillVoice(gender, k)));
        }

        Assert.Equal(83, paths.Count);
        Assert.Equal(83, paths.Distinct(StringComparer.Ordinal).Count());
        foreach (string path in paths)
        {
            Assert.True(File.Exists(Path.Combine(RepoPaths.ContentDirectory, path.Replace('/', Path.DirectorySeparatorChar))), $"missing {path}");
        }

        // 牌种到序号的公式覆盖 1..34 且无重复，且筒/条与音频文件顺序一致。
        var tiles = ContentCatalog.Load(RepoPaths.ContentDirectory).TileTypes;
        var indices = tiles.Select(AudioPaths.TileVoiceIndex).Order().ToList();
        Assert.Equal(Enumerable.Range(1, 34), indices);
        Assert.Equal(1, AudioPaths.TileVoiceIndex(new TileType(0, SuitType.Character, 1)));
        Assert.Equal(9, AudioPaths.TileVoiceIndex(new TileType(8, SuitType.Character, 9)));
        Assert.Equal(10, AudioPaths.TileVoiceIndex(new TileType(9, SuitType.Dot, 1)));
        Assert.Equal(18, AudioPaths.TileVoiceIndex(new TileType(17, SuitType.Dot, 9)));
        Assert.Equal(19, AudioPaths.TileVoiceIndex(new TileType(18, SuitType.Bamboo, 1)));
        Assert.Equal(27, AudioPaths.TileVoiceIndex(new TileType(26, SuitType.Bamboo, 9)));
        Assert.Equal(28, AudioPaths.TileVoiceIndex(new TileType(27, SuitType.Wind, 1)));
        Assert.Equal(31, AudioPaths.TileVoiceIndex(new TileType(30, SuitType.Wind, 4)));
        Assert.Equal(32, AudioPaths.TileVoiceIndex(new TileType(31, SuitType.Dragon, 1)));
        Assert.Equal(34, AudioPaths.TileVoiceIndex(new TileType(33, SuitType.Dragon, 3)));
        Assert.Equal("audio/bgm/openning.mp3", AudioPaths.Sfx(SfxKind.Opening));
    }

    [Fact]
    public void PlayerNamePool_Has20ValidUniqueNamesAndExcludesCurrent()
    {
        Assert.Equal(20, PlayerNamePool.Names.Count);
        Assert.Equal(20, PlayerNamePool.Names.Distinct(StringComparer.Ordinal).Count());
        foreach (string name in PlayerNamePool.Names)
        {
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.InRange(name.Length, 1, ClientSettingsData.MaxPlayerNameLength);
            Assert.NotEqual(ClientSettingsData.DefaultPlayerName, name);
        }

        var rng = new Random(42);
        string current = PlayerNamePool.Names[0];
        for (int i = 0; i < 50; i++)
        {
            string picked = PlayerNamePool.PickRandom(exclude: current, rng: rng);
            Assert.Contains(picked, PlayerNamePool.Names);
            Assert.NotEqual(current, picked);
            current = picked;
        }
    }

    [Fact]
    public void SettingsLanPorts_RoundTripAndNormalizeInvalidValues()
    {
        var defaults = new ClientSettingsData();
        Assert.Equal(5001, defaults.LanGamePort);
        Assert.Equal(47777, defaults.LanDiscoveryPort);

        string path = TempFile();
        var custom = new ClientSettingsData(LanGamePort: 6001, LanDiscoveryPort: 48888);
        Assert.True(ClientSettingsStore.Save(path, custom));
        var loaded = ClientSettingsStore.Load(path);
        Assert.Equal(6001, loaded.LanGamePort);
        Assert.Equal(48888, loaded.LanDiscoveryPort);

        Assert.Equal(5001, new ClientSettingsData(LanGamePort: 0).Normalize().LanGamePort);
        Assert.Equal(5001, new ClientSettingsData(LanGamePort: -1).Normalize().LanGamePort);
        Assert.Equal(5001, new ClientSettingsData(LanGamePort: 70000).Normalize().LanGamePort);
        Assert.Equal(47777, new ClientSettingsData(LanDiscoveryPort: 0).Normalize().LanDiscoveryPort);
        Assert.Equal(47777, new ClientSettingsData(LanDiscoveryPort: -1).Normalize().LanDiscoveryPort);
        Assert.Equal(47777, new ClientSettingsData(LanDiscoveryPort: 70000).Normalize().LanDiscoveryPort);
    }
}
