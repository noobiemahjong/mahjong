using System.Text.Json;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Content;

/// <summary>
/// 客户端美术/字体/音频清单与四朝向牌面路径映射；直接读磁盘上的 <c>content/</c>，不引用 Godot。
/// </summary>
public sealed class ClientAssetManifestTests
{
    private const string PinnedServerContentHash = "f0042522874b4bfbc57f6658a2c7aa1139020bee5640c07f25873a5dba204e07";

    private static readonly TileSpritePose[] Poses =
    [
        TileSpritePose.Standing,
        TileSpritePose.Flat,
        TileSpritePose.BackStanding,
        TileSpritePose.BackFlat,
    ];

    private static string ContentFile(string relative) =>
        Path.Combine(RepoPaths.ContentDirectory, relative.Replace('/', Path.DirectorySeparatorChar));

    private static List<string> ReadTargets(string manifestRelative, out List<JsonElement> entries)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(ContentFile(manifestRelative)));
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
        entries = document.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
        foreach (var entry in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("source").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("usage").GetString()));
            if (entry.TryGetProperty("ninePatch", out var nine))
            {
                Assert.Equal(4, nine.GetArrayLength());
            }
        }

        return entries.Select(e => e.GetProperty("target").GetString()!).ToList();
    }

    private static IReadOnlyList<TileType> AllTileTypes() =>
        ContentCatalog.Load(RepoPaths.ContentDirectory).TileTypes;

    [Fact]
    public void AllManifestEntries_ExistOnDiskAndCountsMatch()
    {
        var art = ReadTargets("art/manifest.json", out _);
        var fonts = ReadTargets("fonts/manifest.json", out _);
        var audio = ReadTargets("audio/manifest.json", out _);

        foreach (var target in art.Concat(fonts).Concat(audio))
        {
            Assert.True(File.Exists(ContentFile(target)), $"missing on disk: {target}");
        }

        Assert.Equal(art.Count, art.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(285, art.Count(t => t.EndsWith(".png", StringComparison.Ordinal)));
        Assert.Equal(4, art.Count(t => t.EndsWith(".jpg", StringComparison.Ordinal)));
        Assert.Equal(4, fonts.Count(t => t.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(83, audio.Count(t => t.EndsWith(".mp3", StringComparison.Ordinal)));
        Assert.Equal(2, audio.Count(t => t.EndsWith(".wav", StringComparison.Ordinal)));
        Assert.Equal(289, art.Count);
        Assert.Equal(4, fonts.Count);
        Assert.Equal(85, audio.Count);

        // 清单无缺项：磁盘上的资源文件都登记在清单里。
        AssertDiskMatchesManifest("art", art);
        AssertDiskMatchesManifest("fonts", fonts);
        AssertDiskMatchesManifest("audio", audio);
    }

    private static void AssertDiskMatchesManifest(string directory, List<string> targets)
    {
        var root = ContentFile(directory);
        var onDisk = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(RepoPaths.ContentDirectory, p).Replace('\\', '/'))
            .Where(p => !p.EndsWith("/manifest.json", StringComparison.Ordinal))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(targets.OrderBy(p => p, StringComparer.Ordinal), onDisk);
    }

    [Fact]
    public void TileArtPaths_CoversAll34TilesAcross4RelativeSeats()
    {
        var types = AllTileTypes();
        Assert.Equal(34, types.Count);

        var codes = new HashSet<int>();
        foreach (var type in types)
        {
            Assert.True(codes.Add(TileArtPaths.ToLegacyCode(type)), $"duplicate code for tile {type.Id}");
            for (byte seat = 0; seat < TileArtPaths.RelativeSeatCount; seat++)
            {
                foreach (var pose in Poses)
                {
                    var path = TileArtPaths.RelativePath(seat, pose, type);
                    Assert.True(File.Exists(ContentFile(path)), $"missing sprite {path} (tile {type.Id}, seat {seat}, {pose})");
                }
            }
        }
    }

    [Theory]
    [InlineData(0, TileSpritePose.Standing, "art/cards/0/0_11.png")]
    [InlineData(0, TileSpritePose.Flat, "art/cards/0/1_11.png")]
    [InlineData(0, TileSpritePose.BackStanding, "art/cards/0/1_00.png")]
    [InlineData(0, TileSpritePose.BackFlat, "art/cards/0/1_00.png")]
    [InlineData(1, TileSpritePose.BackStanding, "art/cards/1/0_00.png")]
    [InlineData(2, TileSpritePose.BackFlat, "art/cards/2/1_00.png")]
    [InlineData(3, TileSpritePose.Standing, "art/cards/3/1_11.png")]
    [InlineData(3, TileSpritePose.Flat, "art/cards/3/1_11.png")]
    public void TileArtPaths_FollowsPoseRules(byte seat, TileSpritePose pose, string expected)
    {
        var oneCharacter = new TileType(0, SuitType.Character, 1);
        Assert.Equal(expected, TileArtPaths.RelativePath(seat, pose, oneCharacter));
    }

    [Fact]
    public void TileArtPaths_LegacyCodesFollowSuitRanges()
    {
        Assert.Equal(11, TileArtPaths.ToLegacyCode(new TileType(0, SuitType.Character, 1)));
        Assert.Equal(21, TileArtPaths.ToLegacyCode(new TileType(9, SuitType.Dot, 1)));
        Assert.Equal(25, TileArtPaths.ToLegacyCode(new TileType(13, SuitType.Dot, 5)));
        Assert.Equal(31, TileArtPaths.ToLegacyCode(new TileType(18, SuitType.Bamboo, 1)));
        Assert.Equal(39, TileArtPaths.ToLegacyCode(new TileType(26, SuitType.Bamboo, 9)));
        Assert.Equal(44, TileArtPaths.ToLegacyCode(new TileType(30, SuitType.Wind, 4)));
        Assert.Equal(53, TileArtPaths.ToLegacyCode(new TileType(33, SuitType.Dragon, 3)));
    }

    [Fact]
    public void TileArtPaths_RejectsOutOfRangeInputs()
    {
        var tile = new TileType(0, SuitType.Character, 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => TileArtPaths.RelativePath(4, TileSpritePose.Flat, tile));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileArtPaths.RelativePath(0, (TileSpritePose)9, tile));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileArtPaths.ToLegacyCode(new TileType(0, SuitType.Dragon, 4)));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileArtPaths.ToLegacyCode(default));
    }

    [Theory]
    [InlineData("joker")]
    [InlineData("winning")]
    [InlineData("discard")]
    [InlineData("any")]
    [InlineData("hand")]
    public void MarkPath_ResolvesToExistingFile(string name)
    {
        Assert.True(File.Exists(ContentFile(TileArtPaths.MarkPath(name))));
    }

    [Fact]
    public void MarkPath_UnknownNameThrows()
    {
        Assert.Throws<ArgumentException>(() => TileArtPaths.MarkPath("nope"));
    }

    [Fact]
    public void AvatarPaths_Covers1To18AndClampsOutOfRange()
    {
        for (ushort id = 1; id <= 18; id++)
        {
            var path = TileArtPaths.AvatarPath(id);
            Assert.Equal($"art/avatars/avatar{id:D2}.png", path);
            Assert.True(File.Exists(ContentFile(path)));
        }

        Assert.Equal("art/avatars/avatar01.png", TileArtPaths.AvatarPath(0));
        Assert.Equal("art/avatars/avatar01.png", TileArtPaths.AvatarPath(19));
        Assert.Equal("art/avatars/avatar01.png", TileArtPaths.AvatarPath(ushort.MaxValue));
    }

    [Fact]
    public void ServerContentManifestHash_RemainsUnchanged()
    {
        var catalog = ContentCatalog.Load(RepoPaths.ContentDirectory);
        Assert.Equal(PinnedServerContentHash, catalog.ContentHashHex);

        using var manifest = JsonDocument.Parse(File.ReadAllBytes(ContentFile("manifest.json")));
        Assert.Equal(PinnedServerContentHash, manifest.RootElement.GetProperty("contentHash").GetString());
        var keys = manifest.RootElement.GetProperty("files").EnumerateObject().Select(p => p.Name).ToList();
        Assert.DoesNotContain(keys, k => k.StartsWith("art/", StringComparison.Ordinal)
            || k.StartsWith("fonts/", StringComparison.Ordinal)
            || k.StartsWith("audio/", StringComparison.Ordinal));
    }

    [Fact]
    public void ClientContentRulesAndManifest_MatchRootContent()
    {
        string clientContentDir = Path.GetFullPath(
            Path.Combine(RepoPaths.ContentDirectory, "..", "src", "Mahjong.Client", "content"));
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(RepoPaths.ContentDirectory, "rules.json")),
            File.ReadAllBytes(Path.Combine(clientContentDir, "rules.json")));
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(RepoPaths.ContentDirectory, "manifest.json")),
            File.ReadAllBytes(Path.Combine(clientContentDir, "manifest.json")));

        var catalog = ContentCatalog.Load(clientContentDir);
        Assert.Equal(4, catalog.Variants.HorseCount);
    }
}
