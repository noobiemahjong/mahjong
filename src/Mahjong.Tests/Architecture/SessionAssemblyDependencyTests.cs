using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Mahjong.Session;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Architecture;

/// <summary>
/// Mahjong.Session 的宿主导入守卫：反射断言引用集不含 Godot*、Mahjong.Client/Server 与发现层之外的 System.Net*；
/// 递归扫描会话工程源码（排除 bin/obj，等价于 csproj 默认 Compile 项），去注释后禁止网络、IO、并发/锁、
/// 墙钟、计时抽象、睡眠与随机静态源等 token。Network/ 子树豁免网络/线程/锁/IO/计时所需的 token（T-2 §9 C14），
/// Thread.Sleep 与 Random.Shared 全目录禁，逻辑文件零豁免。
/// 两条守卫都做「有牙」自检，避免空集断言恒真。
/// </summary>
public sealed class SessionAssemblyDependencyTests
{
    private const string SessionAssemblyName = "Mahjong.Session";

    private static readonly string[] EngineAssemblyPrefixes = ["Godot"];

    private static readonly string[] ForbiddenHostAssemblies = ["Mahjong.Client", "Mahjong.Server"];

    /// <summary>
    /// 发现层与传输层放行的引用程序集：网络套接字、IP 端点、网卡枚举与 WebSocket。
    /// 按精确匹配放行；其余 System.Net.*（含 System.Net.Http）仍属违规。
    /// </summary>
    private static readonly string[] AllowedNetworkReferenceAssemblies =
    [
        "System.Net.Primitives",
        "System.Net.Sockets",
        "System.Net.NetworkInformation",
        "System.Net.WebSockets",
        "System.Net.WebSockets.Client",
    ];

    /// <summary>
    /// 会话源码禁止出现的 token：网络/HTTP、IO、线程与锁、睡眠/延迟、真实时钟、计时抽象与静态随机源。
    /// <c>Thread</c> 是 <c>Thread.Sleep</c> 的超集（同时拦 ThreadPool/new Thread）；<c>Environment.TickCount</c>
    /// 同时拦 TickCount64 前缀；<c>TimeProvider</c> 只允许 <c>Network/</c> 使用（T-2 §9 C14）；契约 §9.4 点名的六个 token 全部包含在内。
    /// </summary>
    private static readonly string[] ForbiddenSourceTokens =
    [
        "System.Net",
        "HttpClient",
        "Socket",
        "System.IO",
        "Thread",
        "Thread.Sleep",
        "Task.Delay",
        "Task.Run",
        "lock",
        "DateTime.Now",
        "DateTime.UtcNow",
        "DateTimeOffset",
        "Stopwatch",
        "TimeProvider",
        "Environment.TickCount",
        "Random.Shared",
    ];

    /// <summary>
    /// Network/ 源码可使用的 token：发现层与传输宿主需要套接字、异步延迟、锁与时间源类型（含计时抽象
    /// <c>TimeProvider</c>）；与 <see cref="ForbiddenSourceTokens"/> 成对维护，只加一侧等于空操作或误杀。
    /// </summary>
    private static readonly string[] NetworkExemptSourceTokens =
    [
        "System.Net",
        "Socket",
        "System.IO",
        "Thread",
        "Task.Delay",
        "Task.Run",
        "lock",
        "DateTime.Now",
        "DateTime.UtcNow",
        "DateTimeOffset",
        "Stopwatch",
        "TimeProvider",
        "Environment.TickCount",
    ];

    /// <summary>全目录禁用的 token：先于 Network/ 豁免判定，逻辑文件与网络文件都不放行。</summary>
    private static readonly string[] GloballyForbiddenSourceTokens =
    [
        "Thread.Sleep",
        "Random.Shared",
    ];

    [Fact]
    public void ReferenceSetIsReadableAndPointsAtTheSessionAssembly()
    {
        string[] names = ReferenceNames();

        Assert.Equal(SessionAssemblyName, SessionAssembly.GetName().Name);
        Assert.NotEmpty(names);
        Assert.Contains("Mahjong.Core", names);
    }

    [Fact]
    public void SessionAssembly_DoesNotReferenceNetworkEngineOrHostAssemblies()
    {
        // 有牙自检：谓词必须命中合成违规名、放行合法名，否则下面的 Empty 断言可能是恒真。
        Assert.True(IsForbiddenReferenceName("System.Net.Http"));
        Assert.True(IsForbiddenReferenceName("System.Net.NameResolution"));
        Assert.True(IsForbiddenReferenceName("System.Net.Security"));
        Assert.True(IsForbiddenReferenceName("GodotSharp"));
        Assert.True(IsForbiddenReferenceName("mahjong.client"));
        Assert.False(IsForbiddenReferenceName("System.Net.Sockets"));
        Assert.False(IsForbiddenReferenceName("System.Net.Primitives"));
        Assert.False(IsForbiddenReferenceName("System.Net.NetworkInformation"));
        Assert.False(IsForbiddenReferenceName("Mahjong.Core"));
        Assert.False(IsForbiddenReferenceName("System.Runtime"));

        string[] offenders = ReferenceNames().Where(IsForbiddenReferenceName).ToArray();
        Assert.Empty(offenders);
    }

    [Fact]
    public void SessionSources_ContainNoNetworkIoConcurrencyClockSleepOrDelay()
    {
        string[] files = SessionSourceFiles();
        Assert.True(files.Length >= 12, $"Session 源码文件数 {files.Length}，少于预期 12，扫描可能没覆盖真实源码。");
        Assert.Contains(files, path => Path.GetFileName(path) == "GameSession.cs");
        Assert.Contains(files, path => Path.GetFileName(path) == "SyncStreamHub.cs");
        Assert.Contains(files, path => Path.GetFileName(path) == "MirrorSyncChannel.cs");
        Assert.Contains(files, IsNetworkSourcePath);
        Assert.Contains(files, path => !IsNetworkSourcePath(path));

        List<string> offenders = [];
        foreach (string path in files)
        {
            string source = File.ReadAllText(path);
            Assert.False(string.IsNullOrWhiteSpace(source), $"{Path.GetFileName(path)} 内容为空。");
            foreach (string token in FindForbiddenSourceTokens(source, IsNetworkSourcePath(path)))
            {
                offenders.Add($"{path}: {token}");
            }
        }

        Assert.Empty(offenders);
    }

    [Fact]
    public void SourceScanner_DetectsForbiddenTokensAndIgnoresComments()
    {
        const string dirty = """
            using System.Net.Sockets;
            using System.IO;
            internal sealed class Dirty
            {
                private readonly object _gate = new();

                internal void UsesForbiddenApis()
                {
                    object socket = new Socket();
                    HttpClient client = new();
                    Thread.Sleep(1);
                    _ = Task.Delay(1);
                    _ = Task.Run(() => 1);
                    _ = DateTime.Now;
                    _ = DateTime.UtcNow;
                    _ = DateTimeOffset.UtcNow;
                    Stopwatch stopwatch = new();
                    _ = TimeProvider.System;
                    _ = Environment.TickCount;
                    _ = Random.Shared;
                    lock (_gate)
                    {
                        _ = socket;
                        _ = client;
                        _ = stopwatch;
                    }

                    lock(_gate)
                    {
                    }
                }
            }
            """;

        // 声明顺序稳定：去注释后按 token 表顺序命中。
        Assert.Equal(ForbiddenSourceTokens, FindForbiddenSourceTokens(dirty));

        // 注释里的同名文字（含 XML doc）不得误报。
        const string clean = """
            /// <summary>不引用 System.Net、Socket、Thread.Sleep、DateTime.Now、Environment.TickCount、Task.Delay。</summary>
            // System.Net Socket Thread.Sleep DateTime.Now Environment.TickCount Task.Delay
            /* System.Net Socket Thread.Sleep DateTime.Now Environment.TickCount Task.Delay lock ( */
            internal sealed class Clean
            {
                internal int Value => 1;
            }
            """;

        Assert.Empty(FindForbiddenSourceTokens(clean));

        // Network/ 豁免：发现层需要的网络、延迟、锁与时间源 token 全部放行。
        const string networkClean = """
            using System.IO;
            using System.Net;
            using System.Net.Sockets;
            using System.Threading;

            internal sealed class NetworkClean
            {
                private readonly object _gate = new();

                internal async Task UsesDiscoveryApis()
                {
                    using Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    _ = Task.Delay(1);
                    _ = Task.Run(() => 1);
                    _ = DateTime.Now;
                    _ = DateTime.UtcNow;
                    _ = DateTimeOffset.UtcNow;
                    Stopwatch stopwatch = new();
                    _ = TimeProvider.System;
                    _ = Environment.TickCount;
                    ThreadPool.QueueUserWorkItem(_ => { });
                    lock (_gate)
                    {
                        _ = socket;
                        _ = stopwatch;
                    }

                    await Task.CompletedTask;
                }
            }
            """;

        Assert.Empty(FindForbiddenSourceTokens(networkClean, isNetworkSource: true));

        // 逻辑文件零豁免：同一份样本按默认（非 Network/）扫描仍然命中，计时抽象也不例外。
        Assert.Contains("System.Net", FindForbiddenSourceTokens(networkClean));
        Assert.Contains("Socket", FindForbiddenSourceTokens(networkClean));
        Assert.Contains("TimeProvider", FindForbiddenSourceTokens(networkClean));

        // 全局禁用先于豁免：Network/ 里的 Thread.Sleep 与 Random.Shared 仍然命中，HttpClient 也不在豁免表内。
        const string networkBanned = """
            using System.Net.Http;

            internal sealed class NetworkBanned
            {
                internal void Run()
                {
                    HttpClient client = new();
                    Thread.Sleep(1);
                    _ = Random.Shared;
                    _ = client;
                }
            }
            """;

        string[] expectedNetworkBanned = ["HttpClient", "Thread.Sleep", "Random.Shared"];
        Assert.Equal(expectedNetworkBanned, FindForbiddenSourceTokens(networkBanned, isNetworkSource: true));
    }

    /// <summary>
    /// C14 的计时豁免必须成对：两张表都登记 <c>TimeProvider</c>，逻辑文件命中、Network/ 放行。
    /// 只加一侧会让豁免失效或误杀 Discovery/，所以先钉表项，再用同一份样本断言两侧结论相反。
    /// </summary>
    [Fact]
    public void SourceScanner_ExemptsTimeProviderOnlyUnderNetwork()
    {
        Assert.Contains("TimeProvider", ForbiddenSourceTokens, StringComparer.Ordinal);
        Assert.Contains("TimeProvider", NetworkExemptSourceTokens, StringComparer.Ordinal);
        Assert.Equal(NetworkExemptSourceTokens.Length + 3, ForbiddenSourceTokens.Length);

        // 正样例：计时抽象在逻辑文件命中，在 Network/ 放行。
        const string sample = """
            internal sealed class ClockUser
            {
                internal long Read() => TimeProvider.System.GetTimestamp();
            }
            """;

        string[] expectedLogical = ["TimeProvider"];
        Assert.Equal(expectedLogical, FindForbiddenSourceTokens(sample));
        Assert.Empty(FindForbiddenSourceTokens(sample, isNetworkSource: true));

        // 负样例：Network/ 只放行豁免表项（墙钟 token 在此列），HttpClient 不在豁免表内仍命中。
        const string mixed = """
            internal sealed class MixedClock
            {
                internal void Run()
                {
                    HttpClient client = new();
                    _ = DateTime.UtcNow;
                    _ = TimeProvider.System;
                    _ = client;
                }
            }
            """;

        string[] expectedMixedLogical = ["HttpClient", "DateTime.UtcNow", "TimeProvider"];
        Assert.Equal(expectedMixedLogical, FindForbiddenSourceTokens(mixed));
        string[] expectedMixedNetwork = ["HttpClient"];
        Assert.Equal(expectedMixedNetwork, FindForbiddenSourceTokens(mixed, isNetworkSource: true));
    }

    private static Assembly SessionAssembly => typeof(GameSession).Assembly;

    private static string[] ReferenceNames() =>
        SessionAssembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .ToArray();

    private static bool IsForbiddenReferenceName(string name)
    {
        if (EngineAssemblyPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (ForbiddenHostAssemblies.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        return name.StartsWith("System.Net", StringComparison.OrdinalIgnoreCase)
            && !AllowedNetworkReferenceAssemblies.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>路径是否位于 <c>Network/</c> 子树；同时接受正斜杠与反斜杠。</summary>
    internal static bool IsNetworkSourcePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return path.Replace('\\', '/').Contains("/Network/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 递归枚举会话工程源码，排除编译输出目录：与 csproj 默认 Compile 项（<c>**/*.cs</c>，隐式排除 bin/obj）
    /// 等价，源码迁到子目录后仍被扫描。
    /// </summary>
    private static string[] SessionSourceFiles()
    {
        string separator = Path.DirectorySeparatorChar.ToString();
        string[] buildDirectories = [separator + "bin" + separator, separator + "obj" + separator];
        return Directory
            .GetFiles(
                Path.Combine(RepoPaths.Root, "src", "Mahjong.Session"),
                "*.cs",
                SearchOption.AllDirectories)
            .Where(path => !buildDirectories.Any(
                buildDirectory => path.Contains(buildDirectory, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>按逻辑文件（非 Network/）的规则返回命中项；字符串/字符字面量保留。</summary>
    internal static string[] FindForbiddenSourceTokens(string source) =>
        FindForbiddenSourceTokens(source, isNetworkSource: false);

    /// <summary>
    /// 去掉 C# 注释后按 token 表顺序返回命中项；字符串/字符字面量保留（其中出现的 token 同样判违规）。
    /// <paramref name="isNetworkSource"/> 为 true 时跳过 Network/ 豁免表，但 Thread.Sleep 与 Random.Shared
    /// 先于豁免判定，逻辑文件与网络文件一律命中。
    /// </summary>
    internal static string[] FindForbiddenSourceTokens(string source, bool isNetworkSource)
    {
        string code = StripComments(source);
        return ForbiddenSourceTokens
            .Where(token => ContainsToken(code, token))
            .Where(token => !isNetworkSource || IsGloballyForbiddenToken(token) || !IsNetworkExemptToken(token))
            .ToArray();
    }

    private static bool ContainsToken(string code, string token) =>
        string.Equals(token, LockToken, StringComparison.Ordinal)
            ? LockStatementPattern.IsMatch(code)
            : code.Contains(token, StringComparison.Ordinal);

    private static bool IsGloballyForbiddenToken(string token) =>
        GloballyForbiddenSourceTokens.Contains(token, StringComparer.Ordinal);

    private static bool IsNetworkExemptToken(string token) =>
        NetworkExemptSourceTokens.Contains(token, StringComparer.Ordinal);

    /// <summary>锁关键字 token：按关键字边界匹配，避免把以 <c>...Lock(</c> 结尾的标识符误判成锁语句。</summary>
    private const string LockToken = "lock";

    /// <summary>匹配锁语句（<c>lock (</c> 或 <c>lock(</c>），前一个字符不能是标识符字符。</summary>
    private static readonly Regex LockStatementPattern = new(@"\block\s*\(", RegexOptions.Compiled);

    /// <summary>去掉行注释、块注释（含 XML doc）与字符串/字符转义干扰，保留代码行分隔。</summary>
    internal static string StripComments(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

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
                builder.Append(current);
                if (current == '"')
                {
                    if (next == '"')
                    {
                        builder.Append(next);
                        index++;
                    }
                    else
                    {
                        inVerbatimString = false;
                    }
                }

                continue;
            }

            if (inString || inChar)
            {
                builder.Append(current);
                if (current == '\\')
                {
                    if (next != '\0')
                    {
                        builder.Append(next);
                        index++;
                    }

                    continue;
                }

                if (inString && current == '"')
                {
                    inString = false;
                }
                else if (inChar && current == '\'')
                {
                    inChar = false;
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
                builder.Append(current).Append(next);
                index++;
                continue;
            }

            if (current == '"')
            {
                inString = true;
                builder.Append(current);
                continue;
            }

            if (current == '\'')
            {
                inChar = true;
                builder.Append(current);
                continue;
            }

            builder.Append(current);
        }

        return builder.ToString();
    }
}
