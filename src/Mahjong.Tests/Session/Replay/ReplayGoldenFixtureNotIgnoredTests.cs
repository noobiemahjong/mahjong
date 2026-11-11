using System.ComponentModel;
using System.Diagnostics;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 断言 6：金标夹具未被忽略——在含 .git 的仓库根执行
/// <c>git check-ignore -v src/Mahjong.Tests/fixtures/replay/20261031.mjr</c>，判据是退出码 1 且 stdout 为空。
/// 仓库根从 <see cref="AppContext.BaseDirectory"/> 向上找；git 不可用或仓库根定位失败直接判失败，不静默跳过。
/// </summary>
public sealed class ReplayGoldenFixtureNotIgnoredTests
{
    /// <summary>git 子进程的等待上限；超时判失败并给出原因。</summary>
    private const int GitTimeoutMilliseconds = 15_000;

    /// <summary>夹具相对仓库根的路径，作为 git 的工作目录相对参数。</summary>
    private const string FixtureRelativePath = ReplayGoldenFixture.RelativePath;

    [Fact]
    public void Fixture_IsNotMatchedByAnyIgnoreRule()
    {
        string repositoryRoot = FindRepositoryRoot();
        string fixturePath = Path.Combine(repositoryRoot, FixtureRelativePath);
        Assert.True(
            File.Exists(fixturePath),
            "仓库内的夹具不可见，无法验证忽略规则：" + fixturePath);
        Assert.True(
            File.Exists(ReplayGoldenFixture.FilePath),
            "构建未把夹具复制到测试输出目录：" + ReplayGoldenFixture.FilePath);

        ProcessStartInfo startInfo = new("git")
        {
            WorkingDirectory = repositoryRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("check-ignore");
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add(FixtureRelativePath);

        Process process;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Process.Start 返回 null。");
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException(
                "git 不可用，无法验证夹具未被忽略：" + exception.Message,
                exception);
        }

        using (process)
        {
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            Assert.True(
                process.WaitForExit(GitTimeoutMilliseconds),
                "git check-ignore 在 " + GitTimeoutMilliseconds + " ms 内未退出。");
            Assert.True(
                process.ExitCode == 1,
                "git check-ignore 应退出 1（无匹配），实际 " + process.ExitCode
                + "；stdout=[" + stdout + "]；stderr=[" + stderr + "]");
            Assert.True(
                stdout.Length == 0,
                "git check-ignore 无匹配时 stdout 必须为空，实际：[" + stdout + "]");
        }
    }

    /// <summary>从测试输出目录向上找第一个含 .git（目录或文件）的祖先作为仓库根。</summary>
    /// <returns>仓库根绝对路径。</returns>
    /// <exception cref="InvalidOperationException">没有祖先含 .git，附带已探测目录清单。</exception>
    private static string FindRepositoryRoot()
    {
        List<string> probed = [];
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            probed.Add(directory.FullName);
            string gitPath = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "从 " + AppContext.BaseDirectory + " 向上未找到含 .git 的仓库根；已探测："
            + string.Join(", ", probed));
    }
}
