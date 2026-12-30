using System.Security.Cryptography;
using System.Text;
using Mahjong.Session.Replay;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 回放目录与命名的契约：四级解析顺序（<c>MAHJONG_REPLAY_DIR</c> → 显式目录 → 程序基目录 → 当前工作目录）、
/// 相对值转绝对且不建目录、<c>BuildName</c> 的 UTC 与 InvariantCulture 格式、非法参数、<c>NewReplayId</c> 的 1 万次唯一性。
/// 环境变量是进程级状态，本类放在禁用并行的集合里，并在 finally 还原/清除。
/// </summary>
[Collection("replay-paths")]
public sealed class ReplayPathsTests
{
    [Fact]
    public void Resolve_EnvironmentVariableWinsOverExplicitDirectory()
    {
        using ReplayTempDirectory temp = new();
        string environmentDirectory = temp.PathOf("from-environment");
        string explicitDirectory = temp.PathOf("from-option");

        WithEnvironmentVariable(environmentDirectory, () =>
            Assert.Equal(Path.GetFullPath(environmentDirectory), ReplayPaths.Resolve(explicitDirectory), ignoreCase: true));
    }

    [Fact]
    public void Resolve_ExplicitDirectoryWinsOverBaseDirectoryDefault()
    {
        using ReplayTempDirectory temp = new();
        string explicitDirectory = temp.PathOf("from-option");

        WithEnvironmentVariable(null, () =>
            Assert.Equal(Path.GetFullPath(explicitDirectory), ReplayPaths.Resolve(explicitDirectory), ignoreCase: true));

        WithEnvironmentVariable("   ", () =>
            Assert.Equal(Path.GetFullPath(explicitDirectory), ReplayPaths.Resolve(explicitDirectory), ignoreCase: true));
    }

    [Fact]
    public void Resolve_FallsBackToProgramBaseDirectoryReplays()
    {
        string expected = Path.Combine(Path.GetFullPath(AppContext.BaseDirectory), ReplayPaths.DirectoryName);

        WithEnvironmentVariable(null, () =>
            Assert.Equal(expected, ReplayPaths.Resolve(null), ignoreCase: true));
    }

    [Fact]
    public void Resolve_UsesProgramBaseDirectoryBeforeWorkingDirectoryFallback()
    {
        Assert.False(string.IsNullOrWhiteSpace(AppContext.BaseDirectory));

        WithEnvironmentVariable(null, () =>
        {
            string resolved = ReplayPaths.Resolve();

            Assert.StartsWith(Path.GetFullPath(AppContext.BaseDirectory), resolved, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(ReplayPaths.DirectoryName, resolved, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Resolve_DoesNotFallBackToWorkingDirectoryWhileProgramBaseDirectoryExists()
    {
        using ReplayTempDirectory temp = new();
        string expected = Path.Combine(Path.GetFullPath(AppContext.BaseDirectory), ReplayPaths.DirectoryName);
        string workingDirectoryFallback = Path.Combine(Path.GetFullPath(temp.Root), ReplayPaths.DirectoryName);
        string previousWorkingDirectory = Environment.CurrentDirectory;

        try
        {
            // 进程级 CWD 是全局状态：本类在 DisableParallelization 集合内，且无论如何都在 finally 还原。
            Environment.CurrentDirectory = temp.Root;
            Assert.Equal(Path.GetFullPath(temp.Root), Path.GetFullPath(Environment.CurrentDirectory), ignoreCase: true);

            WithEnvironmentVariable(null, () =>
            {
                string resolved = ReplayPaths.Resolve();

                // 第三级（程序基目录）存在时不回退到第四级（当前工作目录）。
                Assert.Equal(expected, resolved, ignoreCase: true);
                Assert.NotEqual(workingDirectoryFallback, resolved, StringComparer.OrdinalIgnoreCase);

                // 相对显式目录确实按 CWD 解析，说明解析读到 CWD、只是优先级低于程序基目录。
                string relative = Path.Combine("replay-cwd", "relative");
                Assert.Equal(
                    Path.GetFullPath(Path.Combine(temp.Root, relative)),
                    ReplayPaths.Resolve(relative),
                    ignoreCase: true);
            });
        }
        finally
        {
            Environment.CurrentDirectory = previousWorkingDirectory;
        }
    }

    [Fact]
    public void Resolve_RelativeValuesBecomeAbsoluteAndDoNotCreateDirectories()
    {
        string relative = Path.Combine("mahjong-replay-tests", "relative-dir");
        string expected = Path.GetFullPath(relative);

        WithEnvironmentVariable(null, () =>
        {
            Assert.False(Directory.Exists(expected), "解析不得创建目录。");
            Assert.Equal(expected, ReplayPaths.Resolve(relative), ignoreCase: true);
            Assert.False(Directory.Exists(expected), "解析不得创建目录。");
        });

        WithEnvironmentVariable(relative, () =>
        {
            Assert.Equal(expected, ReplayPaths.Resolve(), ignoreCase: true);
            Assert.False(Directory.Exists(expected), "解析不得创建目录。");
        });
    }

    [Fact]
    public void BuildName_UsesUtcSecondPrecisionAndInvariantFormat()
    {
        Assert.Equal(
            "20231114-221320-local-0123456789abcdef.mjr",
            ReplayPaths.BuildName(ReplayPaths.SinglePlayerRoomId, "0123456789abcdef", 1_700_000_000_000));

        Assert.Equal(
            "20231114-221320-local-0123456789abcdef.mjr",
            ReplayPaths.BuildName(ReplayPaths.SinglePlayerRoomId, "0123456789abcdef", 1_700_000_000_999));

        Assert.Equal(
            "19700101-000000-local-0000000000000000.mjr",
            ReplayPaths.BuildName(ReplayPaths.SinglePlayerRoomId, "0000000000000000", 0));

        Assert.Equal(
            "20240101-000000-room42-0123456789abcdef.mjr",
            ReplayPaths.BuildName("room42", "0123456789abcdef", 1_704_067_200_000));

        string name = ReplayPaths.BuildName("local", "0123456789abcdef", 0);
        Assert.EndsWith(ReplayPaths.Extension, name, StringComparison.Ordinal);
        Assert.DoesNotContain("/", name, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", name, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "0123456789abcdef")]
    [InlineData("", "0123456789abcdef")]
    [InlineData("LOCAL", "0123456789abcdef")]
    [InlineData("local-1", "0123456789abcdef")]
    [InlineData("local\n", "0123456789abcdef")]
    [InlineData("local", null)]
    [InlineData("local", "")]
    [InlineData("local", "0123456789ABCDEF")]
    [InlineData("local", "0123456789abcde")]
    [InlineData("local", "0123456789abcdef0")]
    [InlineData("local", "0123456789abcdeZ")]
    [InlineData("local", "0123456789abcdef\n")]
    public void BuildName_RejectsIllegalRoomIdOrReplayId(string? roomId, string? replayId)
    {
        Assert.Throws<ArgumentException>(() => ReplayPaths.BuildName(roomId!, replayId!, 1_700_000_000_000));
    }

    [Fact]
    public void BuildName_RejectsRoomIdLongerThan32Characters()
    {
        Assert.Throws<ArgumentException>(() => ReplayPaths.BuildName(new string('a', 33), "0123456789abcdef", 0));
        Assert.Equal(
            "19700101-000000-" + new string('a', 32) + "-0123456789abcdef.mjr",
            ReplayPaths.BuildName(new string('a', 32), "0123456789abcdef", 0));
    }

    [Fact]
    public void NewReplayId_Is16LowercaseHexAndUniqueAcrossTenThousandCalls()
    {
        HashSet<string> seen = new(StringComparer.Ordinal);

        for (int index = 0; index < 10_000; index++)
        {
            string replayId = ReplayPaths.NewReplayId();

            Assert.Equal(ReplayPaths.ReplayIdLength, replayId.Length);
            Assert.Matches(@"^[0-9a-f]{16}\z", replayId);
            Assert.True(seen.Add(replayId), $"第 {index} 次生成的回放 id 重复：{replayId}。");
        }

        Assert.Equal(10_000, seen.Count);
    }

    [Fact]
    public void DeriveReplayId_IsDeterministicNormalizedAndSensitiveToSeedAndRoomCode()
    {
        const ulong seedA = 0x0123456789ABCDEFUL;
        const ulong seedB = 0x0123456789ABCDEEUL;

        string id1 = ReplayPaths.DeriveReplayId(seedA, "AB12CD");
        string id2 = ReplayPaths.DeriveReplayId(seedA, "  ab12-cd ");
        string id3 = ReplayPaths.DeriveReplayId(seedA, "XY98ZT");
        string id4 = ReplayPaths.DeriveReplayId(seedB, "AB12CD");
        string idEmpty1 = ReplayPaths.DeriveReplayId(seedA, null);
        string idEmpty2 = ReplayPaths.DeriveReplayId(seedA, "   ");

        Assert.Equal(ReplayPaths.ReplayIdLength, id1.Length);
        Assert.Matches(@"^[0-9a-f]{16}\z", id1);
        Assert.Equal(id1, id2);
        Assert.NotEqual(id1, id3);
        Assert.NotEqual(id1, id4);
        Assert.Equal(idEmpty1, idEmpty2);
        Assert.NotEqual(id1, idEmpty1);
    }

    [Fact]
    public void DeriveReplayId_MatchesSystemSha256Prefix()
    {
        const ulong seed = 0x0123456789ABCDEFUL;
        byte[] input = Encoding.UTF8.GetBytes("mjr-id:0123456789abcdef:ab12cd");
        string expected = Convert.ToHexStringLower(SHA256.HashData(input).AsSpan(0, 8));

        Assert.Equal(expected, ReplayPaths.DeriveReplayId(seed, "AB12CD"));
    }

    [Fact]
    public void BuildRoomIdsAndInferMode_DistinguishSingleLanOnlineAndUnknown()
    {
        Assert.Equal("lan", ReplayPaths.BuildLanRoomId(null));
        Assert.Equal("lan", ReplayPaths.BuildLanRoomId("   "));
        Assert.Equal("lanab12cd", ReplayPaths.BuildLanRoomId("AB12-CD"));

        Assert.Equal("online", ReplayPaths.BuildOnlineRoomId(null));
        Assert.Equal("online", ReplayPaths.BuildOnlineRoomId(""));
        Assert.Equal("onlinezx98q2", ReplayPaths.BuildOnlineRoomId("ZX98Q2"));

        Assert.Equal(ReplayMode.SinglePlayer, ReplayPaths.InferMode("20261227-100000-local-0123456789abcdef.mjr", out string? singleRoom));
        Assert.Null(singleRoom);

        Assert.Equal(ReplayMode.Lan, ReplayPaths.InferMode("20261227-100000-lan-0123456789abcdef.mjr", out string? lanRoomNoCode));
        Assert.Null(lanRoomNoCode);

        Assert.Equal(ReplayMode.Lan, ReplayPaths.InferMode("20261227-100000-lanab12cd-0123456789abcdef.mjr", out string? lanRoom));
        Assert.Equal("AB12CD", lanRoom);

        Assert.Equal(ReplayMode.Online, ReplayPaths.InferMode("20261227-100000-onlinezx98q2-0123456789abcdef.mjr", out string? onlineRoom));
        Assert.Equal("ZX98Q2", onlineRoom);

        Assert.Equal(ReplayMode.Online, ReplayPaths.InferMode("20261227-100000-ab34ef-0123456789abcdef.mjr", out string? legacyOnlineRoom));
        Assert.Equal("AB34EF", legacyOnlineRoom);

        Assert.Equal(ReplayMode.Online, ReplayPaths.InferMode("server-0123456789abcdef.mjr", out string? legacyServerNoCode));
        Assert.Null(legacyServerNoCode);

        Assert.Equal(ReplayMode.Online, ReplayPaths.InferMode("server-ab34ef-0123456789abcdef.mjr", out string? legacyServerWithCode));
        Assert.Equal("AB34EF", legacyServerWithCode);

        Assert.Equal(ReplayMode.Unknown, ReplayPaths.InferMode("20261031.mjr", out string? unknownRoom));
        Assert.Null(unknownRoom);
    }

    [Fact]
    public void EnsureDirectory_CreatesMissingDirectoryAndIsIdempotent()
    {
        using ReplayTempDirectory temp = new();
        string target = temp.PathOf(Path.Combine("nested", "replays"));

        Assert.False(Directory.Exists(target));

        string created = ReplayPaths.EnsureDirectory(target);

        Assert.True(Directory.Exists(target));
        Assert.Equal(Path.GetFullPath(target), created, ignoreCase: true);
        Assert.Equal(created, ReplayPaths.EnsureDirectory(target), ignoreCase: true);
        Assert.Throws<ArgumentException>(() => ReplayPaths.EnsureDirectory("   "));
    }

    private static void WithEnvironmentVariable(string? value, Action action)
    {
        string? original = Environment.GetEnvironmentVariable(ReplayPaths.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(ReplayPaths.EnvironmentVariable, value);
            action();
        }
        finally
        {
            Environment.SetEnvironmentVariable(ReplayPaths.EnvironmentVariable, original);
        }
    }
}

/// <summary>与 <see cref="ReplayPathsTests"/> 配套的禁并行集合定义：环境变量是进程级状态。</summary>
[CollectionDefinition("replay-paths", DisableParallelization = true)]
public sealed class ReplayPathsCollection
{
}
