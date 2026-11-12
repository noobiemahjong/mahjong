using System.Reflection;
using System.Text;
using Mahjong.Core;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Architecture;

/// <summary>
/// 依赖方向守卫：Core 必须保持引擎无关、不得反向依赖任何宿主程序集，也不得触碰 <c>System.Net</c>。
/// 读 referenced assemblies 而非只看 ProjectReference，因为传递引用同样会破坏分层；
/// 源码扫描补上「命名空间未出现在引用集但已写进代码」这一层，并对扫描器本身做正负样例自检。
/// </summary>
public sealed class CoreAssemblyDependencyTests
{
    private const string EngineAssemblyPrefix = "Godot";

    private const string SystemNetNamespace = "System.Net";

    private static readonly string[] HostAssemblies = ["Mahjong.Session", "Mahjong.Client", "Mahjong.Server"];

    [Fact]
    public void ReferenceSetIsReadable()
    {
        // 枚举为空时另几条守卫会空断言通过。
        Assert.NotEmpty(ReferencedAssemblyNames());
    }

    [Fact]
    public void CoreDoesNotReferenceEngineAssemblies()
    {
        var offenders = ReferencedAssemblyNames()
            .Where(name => name.StartsWith(EngineAssemblyPrefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void CoreDoesNotReferenceHostAssemblies()
    {
        var offenders = ReferencedAssemblyNames()
            .Where(name => HostAssemblies.Contains(name, StringComparer.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void CoreDoesNotReferenceSystemNetAssemblies()
    {
        string[] names = ReferencedAssemblyNames();
        Assert.NotEmpty(names);

        var offenders = names
            .Where(name => name.StartsWith(SystemNetNamespace, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void CoreSourcesAreReadableAndComplete()
    {
        string[] files = CoreSourceFiles();

        // 有牙自检：文件集为空或没覆盖到代表文件时，下面的「零 System.Net」会是恒真断言。
        Assert.True(files.Length >= 40, $"Core 源码文件数 {files.Length}，少于预期 40，扫描可能没覆盖真实源码。");
        Assert.Contains(files, path => Path.GetFileName(path) == "ProtocolVersion.cs");
        Assert.Contains(files, path => Path.GetFileName(path) == "FrameCodec.cs");
        Assert.Contains(files, path => Path.GetFileName(path) == "GameState.cs");
    }

    [Fact]
    public void CoreSourcesContainNoSystemNet()
    {
        List<string> offenders = [];
        foreach (string path in CoreSourceFiles())
        {
            string source = File.ReadAllText(path);
            Assert.False(string.IsNullOrWhiteSpace(source), $"{Path.GetFileName(path)} 内容为空。");
            if (UsesSystemNet(source))
            {
                offenders.Add(path);
            }
        }

        Assert.Empty(offenders);
    }

    [Fact]
    public void SystemNetScannerFlagsSocketsAndPrimitivesSamplesAndIgnoresComments()
    {
        const string socketsSample = """
            using System.Net.Sockets;

            internal sealed class SocketsSample
            {
                internal void Run()
                {
                    _ = typeof(Socket);
                }
            }
            """;

        const string primitivesSample = """
            using System.Net.Primitives;
            """;

        const string qualifiedSample = """
            internal static class QualifiedSample
            {
                internal static System.Type AddressType => System.Net.IPAddress;
            }
            """;

        // 正样例：Sockets 与 Primitives 都必须命中。
        Assert.True(UsesSystemNet(socketsSample));
        Assert.True(UsesSystemNet(primitivesSample));
        Assert.True(UsesSystemNet(qualifiedSample));

        // 负样例：注释与字符串字面量里的同名文字不得误报。
        const string cleanSample = """
            /// <summary>不引用 System.Net 命名空间。</summary>
            // using System.Net.Sockets;
            /* System.Net.Primitives */
            using System.Text;

            internal sealed class CleanSample
            {
                internal static string EndPoint => "System" + ".Net" + ".Sockets";
            }
            """;
        Assert.False(UsesSystemNet(cleanSample));
        Assert.False(UsesSystemNet(string.Empty));
    }

    private static string[] ReferencedAssemblyNames() =>
        typeof(CoreAssembly).Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .ToArray();

    /// <summary>源码是否出现 <c>System.Net</c> 命名空间；注释与字符串/字符字面量先被剔除。</summary>
    internal static bool UsesSystemNet(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return StripCommentsAndLiterals(source).Contains(SystemNetNamespace, StringComparison.Ordinal);
    }

    /// <summary>递归枚举 Core 工程源码，排除编译输出目录（等价于 csproj 默认 Compile 项）。</summary>
    private static string[] CoreSourceFiles()
    {
        string separator = Path.DirectorySeparatorChar.ToString();
        string[] buildDirectories = [separator + "bin" + separator, separator + "obj" + separator];
        return Directory
            .GetFiles(Path.Combine(RepoPaths.Root, "src", "Mahjong.Core"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !buildDirectories.Any(
                buildDirectory => path.Contains(buildDirectory, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>去掉行注释、块注释（含 XML doc）与字符串/字符字面量的内容，保留代码行分隔。</summary>
    private static string StripCommentsAndLiterals(string source)
    {
        StringBuilder builder = new(source.Length);
        bool inLineComment = false;
        bool inBlockComment = false;
        bool inString = false;
        bool inVerbatimString = false;
        bool inChar = false;

        for (int index = 0; index < source.Length; index++)
        {
            char current = source[index];
            char next = index + 1 < source.Length ? source[index + 1] : '\0';

            if (inLineComment)
            {
                if (current == '\n')
                {
                    inLineComment = false;
                    builder.Append('\n');
                }

                continue;
            }

            if (inBlockComment)
            {
                if (current == '*' && next == '/')
                {
                    inBlockComment = false;
                    index++;
                }
                else if (current == '\n')
                {
                    builder.Append('\n');
                }

                continue;
            }

            if (inVerbatimString)
            {
                if (current == '"')
                {
                    if (next == '"')
                    {
                        index++;
                    }
                    else
                    {
                        inVerbatimString = false;
                        builder.Append('"');
                    }
                }

                continue;
            }

            if (inString || inChar)
            {
                if (current == '\\' && next != '\0')
                {
                    index++;
                    continue;
                }

                if (inString && current == '"')
                {
                    inString = false;
                    builder.Append('"');
                }
                else if (inChar && current == '\'')
                {
                    inChar = false;
                    builder.Append('\'');
                }

                continue;
            }

            if (current == '/' && next == '/')
            {
                inLineComment = true;
                index++;
                continue;
            }

            if (current == '/' && next == '*')
            {
                inBlockComment = true;
                index++;
                continue;
            }

            if (current == '@' && next == '"')
            {
                inVerbatimString = true;
                builder.Append('"');
                index++;
                continue;
            }

            if (current == '"')
            {
                inString = true;
                builder.Append('"');
                continue;
            }

            if (current == '\'')
            {
                inChar = true;
                builder.Append('\'');
                continue;
            }

            builder.Append(current);
        }

        return builder.ToString();
    }
}
