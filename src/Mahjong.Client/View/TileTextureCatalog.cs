using Godot;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;

namespace Mahjong.Client.View;

/// <summary>
/// 牌面/标记/头像贴图的懒加载缓存：路径由 <see cref="TileArtPaths"/> 给出，按 <c>res://content/</c> 前缀加载。
/// 缓存键是相对 <c>content/</c> 的路径；缺图返回 null 并只告警一次。仅限主线程使用。
/// </summary>
public sealed class TileTextureCatalog
{
    /// <summary>Godot 资源前缀。</summary>
    public const string ResourcePrefix = "res://content/";

    private readonly Dictionary<string, Texture2D?> _cache = new(StringComparer.Ordinal);

    /// <summary>已缓存（含缺图占位）的路径数，供诊断。</summary>
    public int CachedCount => _cache.Count;

    /// <summary>取牌面贴图。</summary>
    /// <param name="relativeSeat">相对座位 0–3。</param>
    /// <param name="pose">姿态。</param>
    /// <param name="type">逻辑牌种。</param>
    /// <returns>贴图；文件缺失时为 null。</returns>
    public Texture2D? GetTile(byte relativeSeat, TileSpritePose pose, TileType type) =>
        Get(TileArtPaths.RelativePath(relativeSeat, pose, type));

    /// <summary>取标记贴图（joker / winning / discard / any / hand）。</summary>
    public Texture2D? GetMark(string markName) => Get(TileArtPaths.MarkPath(markName));

    /// <summary>取头像贴图；编号越界钳制回 1。</summary>
    public Texture2D? GetAvatar(ushort avatarId) => Get(TileArtPaths.AvatarPath(avatarId));

    /// <summary>按相对 <c>content/</c> 的路径取贴图；同一路径只加载一次。</summary>
    public Texture2D? Get(string relativePath)
    {
        if (_cache.TryGetValue(relativePath, out var cached))
        {
            return cached;
        }

        var resource = ResourcePrefix + relativePath;
        Texture2D? texture = null;
        if (ResourceLoader.Exists(resource))
        {
            texture = ResourceLoader.Load<Texture2D>(resource);
        }

        if (texture is null)
        {
            GD.PushWarning($"TileTextureCatalog: missing texture {resource}");
        }

        _cache[relativePath] = texture;
        return texture;
    }
}
