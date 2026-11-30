using Mahjong.Core.Content;
using Mahjong.Session.Replay;
using Xunit;

namespace Mahjong.Tests.Session;

public sealed class LocalReplayScannerTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    [Fact]
    public void Scan_ListsValidAndCorruptReplays_SortedByModifiedTimeDescending()
    {
        ContentCatalog content = ContentCatalog.Load(Path.Combine(RepoRoot, "content"));
        string fixture = Path.Combine(RepoRoot, "src", "Mahjong.Tests", "fixtures", "replay", "20261031.mjr");
        Assert.True(File.Exists(fixture), $"Expected replay fixture at {fixture}");

        string tempDir = Path.Combine(Path.GetTempPath(), "mahjong-replay-scan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string validCopy = Path.Combine(tempDir, "older_valid.mjr");
            File.Copy(fixture, validCopy);
            File.SetLastWriteTimeUtc(validCopy, new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc));

            string corruptFile = Path.Combine(tempDir, "newer_corrupt.mjr");
            File.WriteAllBytes(corruptFile, [0x4D, 0x4A, 0x52, 0x00, 0xFF]);
            File.SetLastWriteTimeUtc(corruptFile, new DateTime(2026, 11, 2, 10, 0, 0, DateTimeKind.Utc));

            string ignored = Path.Combine(tempDir, "notes.txt");
            File.WriteAllText(ignored, "ignore me");

            string missingDir = Path.Combine(tempDir, "does-not-exist");
            IReadOnlyList<ReplayListItem> items = LocalReplayScanner.Scan([tempDir, tempDir, missingDir], content);

            Assert.Equal(2, items.Count);

            // 按修改时间倒序：newer_corrupt 在前，older_valid 在后。
            Assert.Equal("newer_corrupt.mjr", items[0].FileName);
            Assert.False(items[0].IsCompatible);
            Assert.False(string.IsNullOrWhiteSpace(items[0].IncompatibilityReason));

            Assert.Equal("older_valid.mjr", items[1].FileName);
            Assert.True(items[1].IsCompatible);
            Assert.True(items[1].FrameCount > 0);
            Assert.True(items[1].RoundCount > 0);
            Assert.Null(items[1].IncompatibilityReason);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Mahjong.sln")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate Mahjong.sln from test base directory.");
    }
}
