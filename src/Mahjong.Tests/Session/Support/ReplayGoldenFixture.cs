using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Session.Replay;
using Mahjong.Tests.Support;

namespace Mahjong.Tests.Session.Support;

/// <summary>
/// 金标回放夹具（seed 20261031）的只读入口：路径、结构常量、8 局 Index 期望值与内容/查表目录。
/// 常量取自夹具实测；测试只读取夹具、不写仓库，重录文件一律落临时目录。
/// </summary>
internal static class ReplayGoldenFixture
{
    /// <summary>夹具文件名，与 seed 同值。</summary>
    internal const string FileName = "20261031.mjr";

    /// <summary>夹具相对仓库根的路径，与 <c>git check-ignore</c> 及文档引用同形。</summary>
    internal const string RelativePath = "src/Mahjong.Tests/fixtures/replay/20261031.mjr";

    /// <summary>夹具的会话随机种子；与会话工厂的 ulong 参数同域。</summary>
    internal const ulong Seed = 20261031UL;

    /// <summary>夹具的逻辑 tick 频率。</summary>
    internal const byte TickRate = 10;

    /// <summary>夹具的局数。</summary>
    internal const int RoundCount = 8;

    /// <summary>Trailer 记录的顶层帧数；批内同步记录只计一帧。</summary>
    internal const int FrameCount = 707;

    /// <summary>同步批展开后的全景记录总数。</summary>
    internal const int ExpandedFrameCount = 3410;

    /// <summary>最后一个顶层帧序号。</summary>
    internal const int LastFrameIndex = 706;

    /// <summary>夹具 Trailer 的全景终态哈希（64 位小写 hex），即 <c>StateHash.ComputePublicView(state, 255)</c>。</summary>
    internal const string FinalStateHash = "496214c5281a99e3616d80450a177a43b560bd6de57baa34626ce3fd748f74fc";

    /// <summary>8 局局首帧序号（Index 顺序，roundNo 1–8）。</summary>
    internal static readonly long[] StartTicks = [1, 96, 189, 282, 375, 468, 524, 615];

    /// <summary>8 局赢家座位（Index 顺序）；-1 表示流局。</summary>
    internal static readonly sbyte[] WinnerSeats = [-1, -1, -1, -1, -1, 0, -1, -1];

    /// <summary>8 局四座净变化（Index 顺序）。</summary>
    internal static readonly int[][] ScoreDeltas =
    [
        [0, 0, 0, 0],
        [0, 0, 0, 0],
        [0, 0, 0, 0],
        [0, 0, 0, 0],
        [0, 0, 0, 0],
        [10, -3, -4, -3],
        [0, 0, 0, 0],
        [0, 0, 0, 0],
    ];

    private static readonly Lazy<ContentCatalog> ContentHolder =
        new(static () => ContentCatalog.Load(RepoPaths.ContentDirectory));

    private static readonly Lazy<TableCatalog> TablesHolder =
        new(static () => TableCatalog.Load(RepoPaths.TablesDirectory));

    /// <summary>仓库 content/ 的只读内容视图。</summary>
    internal static ContentCatalog Content => ContentHolder.Value;

    /// <summary>仓库 content/tables/ 的只读查表视图；仅重录会话需要。</summary>
    internal static TableCatalog Tables => TablesHolder.Value;

    /// <summary>夹具在测试输出目录里的绝对路径（csproj 按 PreserveNewest 复制）。</summary>
    internal static string FilePath => Path.Combine(AppContext.BaseDirectory, "fixtures", "replay", FileName);

    /// <summary>读取夹具全部字节；断言 5 直接解析原始字节。</summary>
    internal static byte[] ReadBytes() => File.ReadAllBytes(FilePath);

    /// <summary>用仓库内容目录打开夹具；返回的数据源由调用方释放。</summary>
    internal static ReplaySource Open() => ReplaySource.Open(FilePath, Content);

    /// <summary>从文件尾 81 字节的 Trailer 里取出终态哈希的 32 个原始字节。</summary>
    /// <param name="file">完整文件字节。</param>
    /// <returns>Trailer 的 finalStateHash 原始字节。</returns>
    internal static byte[] TrailerFinalStateHash(byte[] file)
    {
        int trailerOffset = file.Length - ReplayFormat.TrailerSize;
        return file[(trailerOffset + 16)..(trailerOffset + 48)];
    }
}
