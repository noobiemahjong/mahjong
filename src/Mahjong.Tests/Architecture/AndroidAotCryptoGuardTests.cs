using System.Text.RegularExpressions;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Architecture;

/// <summary>
/// Android <c>linux-bionic-arm64</c> NativeAOT 不携带 OpenSSL 与 Android JNI 加密桥；
/// 客户端及相关工程源码不得调用依赖原生加密层的 .NET BCL 哈希或随机 API。
/// </summary>
public sealed class AndroidAotCryptoGuardTests
{
    private static readonly string[] ScannedProjectDirectories =
    [
        "Mahjong.Core",
        "Mahjong.Session",
        "Mahjong.Client",
    ];

    private static readonly string[] ExcludedDirectorySegments =
    [
        "bin",
        "obj",
        ".godot",
        "android",
    ];

    private static readonly (string Name, Regex Pattern)[] ForbiddenPatterns =
    [
        ("SHA1", new Regex(@"\bSHA1\b", RegexOptions.Compiled)),
        ("SHA256", new Regex(@"\bSHA256\b", RegexOptions.Compiled)),
        ("SHA384", new Regex(@"\bSHA384\b", RegexOptions.Compiled)),
        ("SHA512", new Regex(@"\bSHA512\b", RegexOptions.Compiled)),
        ("MD5", new Regex(@"\bMD5\b", RegexOptions.Compiled)),
        ("IncrementalHash", new Regex(@"\bIncrementalHash\b", RegexOptions.Compiled)),
        ("HMACSHA", new Regex(@"\bHMACSHA\w*", RegexOptions.Compiled)),
        ("RandomNumberGenerator", new Regex(@"\bRandomNumberGenerator\b", RegexOptions.Compiled)),
    ];

    private const string EntropySourceRelativePath = "src/Mahjong.Core/Crypto/EntropySource.cs";

    [Fact]
    public void ClientReachableSources_DoNotUseOpenSslBackedCryptoApis()
    {
        string[] files = CollectSourceFiles();
        Assert.NotEmpty(files);
        Assert.Contains(files, path => NormalizeRelativePath(path) == "src/Mahjong.Session/Replay/ReplayPaths.cs");
        Assert.Contains(files, path => NormalizeRelativePath(path) == EntropySourceRelativePath);

        List<string> offenders = [];
        foreach (string path in files)
        {
            string relativePath = NormalizeRelativePath(path);
            string source = File.ReadAllText(path);
            foreach (string token in FindForbiddenTokens(source, relativePath))
            {
                offenders.Add($"{relativePath}: {token}");
            }
        }

        Assert.Empty(offenders);
    }

    [Fact]
    public void Scanner_FlagsOpenSslApisAndAllowsManagedAlternatives()
    {
        const string dirty = """
            internal sealed class Dirty
            {
                internal void Run()
                {
                    _ = SHA256.HashData(ReadOnlySpan<byte>.Empty);
                    _ = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    RandomNumberGenerator.Fill(Span<byte>.Empty);
                }
            }
            """;

        string[] expectedDirty = ["SHA256", "IncrementalHash", "RandomNumberGenerator"];
        Assert.Equal(expectedDirty, FindForbiddenTokens(dirty, "src/Mahjong.Session/Sample.cs"));

        const string clean = """
            /// <summary>替代 SHA256.HashData 的纯托管实现。</summary>
            // SHA256 IncrementalHash RandomNumberGenerator
            /* SHA256 */
            internal sealed class Clean
            {
                internal void Run()
                {
                    _ = ManagedSha256.HashData(ReadOnlySpan<byte>.Empty);
                    _ = CryptographicOperations.FixedTimeEquals(ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty);
                }
            }
            """;

        Assert.Empty(FindForbiddenTokens(clean, "src/Mahjong.Session/Sample.cs"));

        const string entropySource = """
            internal static class EntropySource
            {
                internal static void Fill(Span<byte> destination)
                {
                    if (OperatingSystem.IsWindows())
                    {
                        RandomNumberGenerator.Fill(destination);
                    }
                }
            }
            """;

        Assert.Empty(FindForbiddenTokens(entropySource, EntropySourceRelativePath));
    }

    private static string[] CollectSourceFiles()
    {
        List<string> files = [];
        foreach (string project in ScannedProjectDirectories)
        {
            string projectDir = Path.Combine(RepoPaths.Root, "src", project);
            foreach (string path in Directory.GetFiles(projectDir, "*.cs", SearchOption.AllDirectories))
            {
                if (IsExcluded(path))
                {
                    continue;
                }

                files.Add(path);
            }
        }

        files.Sort(StringComparer.Ordinal);
        return files.ToArray();
    }

    private static bool IsExcluded(string fullPath)
    {
        string relative = NormalizeRelativePath(fullPath);
        string[] segments = relative.Split('/');
        for (int index = 0; index < segments.Length - 1; index++)
        {
            if (ExcludedDirectorySegments.Contains(segments[index], StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeRelativePath(string fullPath) =>
        Path.GetRelativePath(RepoPaths.Root, fullPath).Replace('\\', '/');

    private static string[] FindForbiddenTokens(string source, string relativePath)
    {
        string code = SessionAssemblyDependencyTests.StripComments(source);
        bool allowRandomNumberGenerator = string.Equals(
            relativePath,
            EntropySourceRelativePath,
            StringComparison.OrdinalIgnoreCase);

        List<string> hits = [];
        foreach ((string name, Regex pattern) in ForbiddenPatterns)
        {
            if (allowRandomNumberGenerator && string.Equals(name, "RandomNumberGenerator", StringComparison.Ordinal))
            {
                continue;
            }

            if (pattern.IsMatch(code))
            {
                hits.Add(name);
            }
        }

        return hits.ToArray();
    }
}
