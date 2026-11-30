using Godot;
using Mahjong.Core.Content;

namespace Mahjong.Client;

/// <summary>
/// 客户端内容根目录解析：桌面端沿用 <see cref="ContentPaths.Resolve"/>；
/// Android（或包内资源场景）将 <c>res://content/</c> 中的规则 JSON 与 6 个查表 <c>.bytes</c>
/// 解包到 <c>user://content/</c> 后返回真实文件系统路径，供 <see cref="ContentCatalog"/> 与
/// <c>TableCatalog</c> 读取，保持 <c>Mahjong.Core</c> 零引擎依赖。
/// </summary>
public static class ClientContentPaths
{
    private const string ResourceRoot = "res://content";
    private const string UserRoot = "user://content";

    private static readonly string[] RequiredRelativeFiles =
    [
        "manifest.json",
        "rules.json",
        "skills.json",
        "suits.json",
        "tiles.json",
        "tables/ai_dictionary_dragon.bytes",
        "tables/ai_dictionary_normal.bytes",
        "tables/ai_dictionary_wind.bytes",
        "tables/dictionary_dragon.bytes",
        "tables/dictionary_normal.bytes",
        "tables/dictionary_wind.bytes",
    ];

    private static string? s_resolvedAndroidDir;

    /// <summary>
    /// 解析客户端可读的 <c>content/</c> 文件系统路径。
    /// 优先级：环境变量 <c>MAHJONG_CONTENT_DIR</c> → 非 Android 平台的 <see cref="ContentPaths.Resolve"/> →
    /// <c>res://content/</c> 解包到 <c>user://content/</c>。
    /// </summary>
    /// <returns><c>content/</c> 绝对路径。</returns>
    public static string Resolve()
    {
        if (!string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(ContentPaths.EnvironmentVariable)))
        {
            return ContentPaths.Resolve();
        }

        if (!OS.HasFeature("android"))
        {
            try
            {
                return ContentPaths.Resolve();
            }
            catch (ContentLoadException) when (Godot.FileAccess.FileExists($"{ResourceRoot}/manifest.json"))
            {
                // 桌面打包未外置 content/ 目录时，回退到 pck 内嵌资源解包。
            }
        }

        return EnsureUnpackedFromPack();
    }

    private static string EnsureUnpackedFromPack()
    {
        if (s_resolvedAndroidDir is not null)
        {
            return s_resolvedAndroidDir;
        }

        string targetRoot = ProjectSettings.GlobalizePath(UserRoot);
        byte[] packManifest = ReadPackBytes($"{ResourceRoot}/manifest.json");
        string targetManifestPath = Path.Combine(targetRoot, "manifest.json");

        if (IsUpToDate(targetRoot, targetManifestPath, packManifest))
        {
            s_resolvedAndroidDir = targetRoot;
            return targetRoot;
        }

        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(Path.Combine(targetRoot, "tables"));

        foreach (string relative in RequiredRelativeFiles)
        {
            if (relative == "manifest.json")
            {
                continue;
            }

            byte[] data = ReadPackBytes($"{ResourceRoot}/{relative}");
            string destination = Path.Combine(targetRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllBytes(destination, data);
        }

        // manifest.json 最后写入，作为整批解包完成的原子标记。
        File.WriteAllBytes(targetManifestPath, packManifest);
        s_resolvedAndroidDir = targetRoot;
        return targetRoot;
    }

    private static bool IsUpToDate(string targetRoot, string targetManifestPath, byte[] packManifest)
    {
        if (!File.Exists(targetManifestPath))
        {
            return false;
        }

        byte[] existingManifest = File.ReadAllBytes(targetManifestPath);
        if (!existingManifest.AsSpan().SequenceEqual(packManifest))
        {
            return false;
        }

        foreach (string relative in RequiredRelativeFiles)
        {
            string destination = Path.Combine(targetRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(destination))
            {
                return false;
            }
        }

        return true;
    }

    private static byte[] ReadPackBytes(string resourcePath)
    {
        using Godot.FileAccess? file = Godot.FileAccess.Open(resourcePath, Godot.FileAccess.ModeFlags.Read);
        if (file is null)
        {
            throw new ContentLoadException(
                resourcePath,
                $"unable to open packed content file '{resourcePath}': {Godot.FileAccess.GetOpenError()}");
        }

        return file.GetBuffer((long)file.GetLength());
    }
}
