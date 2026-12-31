using Godot;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;

namespace Mahjong.Client.View;

/// <summary>
/// 牌底/牌面分离懒合成缓存（方案 B）与标记/头像贴图缓存：
/// 牌底与透明浮雕牌面路径由 <see cref="TileArtPaths"/> 给出，按 <c>res://content/</c> 前缀加载，
/// 首次请求时在 CPU 端合成并缓存为 <see cref="ImageTexture"/>（不开 mipmap，避免 GL Compatibility 缩小窗口发糊）；缺图返回 null 并只告警一次。
/// 仅限主线程使用。
/// </summary>
public sealed class TileTextureCatalog
{
    /// <summary>Godot 资源前缀。</summary>
    public const string ResourcePrefix = "res://content/";

    private readonly Dictionary<string, Texture2D?> _rawCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Image?> _sourceImageCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Texture2D?> _tileCache = new(StringComparer.Ordinal);

    /// <summary>当前使用的牌底皮肤目录名。</summary>
    public string Skin { get; private set; } = TileArtPaths.DefaultSkin;

    /// <summary>已缓存（含缺图占位）的原始资源路径数，供诊断。</summary>
    public int CachedCount => _rawCache.Count;

    /// <summary>切换牌底皮肤并清空已合成牌面缓存。</summary>
    public void SetSkin(string skin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(skin);
        if (string.Equals(Skin, skin, StringComparison.Ordinal))
        {
            return;
        }

        Skin = skin;
        _tileCache.Clear();
    }

    /// <summary>取运行时合成的牌面贴图（牌底 + 透明浮雕牌面，Linear 无 mipmap 保持缩小锐利）。</summary>
    /// <param name="relativeSeat">相对座位 0–3。</param>
    /// <param name="pose">姿态。</param>
    /// <param name="type">逻辑牌种；牌背姿态下仍会校验其合法性。</param>
    /// <returns>合成贴图；底图缺失时为 null。</returns>
    public Texture2D? GetTile(byte relativeSeat, TileSpritePose pose, TileType type)
    {
        bool isBack = TileArtPaths.IsBackPose(pose);
        int code = TileArtPaths.ToLegacyCode(type);
        string cacheKey = $"tile:{Skin}:{relativeSeat}:{(byte)pose}:{(isBack ? 0 : code)}";
        if (_tileCache.TryGetValue(cacheKey, out Texture2D? cached))
        {
            return cached;
        }

        string basePath = TileArtPaths.BasePath(relativeSeat, pose, Skin);
        Image? baseImg = LoadSourceImage(basePath);
        if (baseImg is null)
        {
            _tileCache[cacheKey] = null;
            return null;
        }

        var composed = (Image)baseImg.Duplicate();
        if (!isBack)
        {
            string facePath = TileArtPaths.FacePath(type);
            Image? faceImg = LoadSourceImage(facePath);
            if (faceImg is not null)
            {
                var faceCopy = (Image)faceImg.Duplicate();
                int quarterTurns = TileArtPaths.FaceRotationQuarterTurns(relativeSeat, pose);
                if (quarterTurns == -1)
                {
                    faceCopy.Rotate90(ClockDirection.Counterclockwise);
                }
                else if (quarterTurns == 1)
                {
                    faceCopy.Rotate90(ClockDirection.Clockwise);
                }

                (float x0n, float y0n, float x1n, float y1n) = GetSafeRect(relativeSeat, pose);
                int x0 = (int)MathF.Round(composed.GetWidth() * x0n);
                int y0 = (int)MathF.Round(composed.GetHeight() * y0n);
                int x1 = (int)MathF.Round(composed.GetWidth() * x1n);
                int y1 = (int)MathF.Round(composed.GetHeight() * y1n);
                int targetW = Math.Max(1, x1 - x0);
                int targetH = Math.Max(1, y1 - y0);

                float scale = MathF.Min((float)targetW / faceCopy.GetWidth(), (float)targetH / faceCopy.GetHeight());
                int newW = Math.Max(1, (int)MathF.Round(faceCopy.GetWidth() * scale));
                int newH = Math.Max(1, (int)MathF.Round(faceCopy.GetHeight() * scale));
                faceCopy.Resize(newW, newH, Image.Interpolation.Lanczos);

                int px = x0 + (targetW - newW) / 2;
                int py = y0 + (targetH - newH) / 2;
                composed.BlendRect(faceCopy, new Rect2I(0, 0, newW, newH), new Vector2I(px, py));
            }
        }

        var texture = ImageTexture.CreateFromImage(composed);
        _tileCache[cacheKey] = texture;
        return texture;
    }

    /// <summary>取标记贴图（joker / winning / discard / any / hand）。</summary>
    public Texture2D? GetMark(string markName) => Get(TileArtPaths.MarkPath(markName));

    /// <summary>取头像贴图；编号越界钳制回 1。</summary>
    public Texture2D? GetAvatar(ushort avatarId) => Get(TileArtPaths.AvatarPath(avatarId));

    /// <summary>按相对 <c>content/</c> 的路径取原始贴图；同一路径只加载一次。</summary>
    public Texture2D? Get(string relativePath)
    {
        if (_rawCache.TryGetValue(relativePath, out var cached))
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

        _rawCache[relativePath] = texture;
        return texture;
    }

    private Image? LoadSourceImage(string relativePath)
    {
        if (_sourceImageCache.TryGetValue(relativePath, out Image? cached))
        {
            return cached;
        }

        Texture2D? tex = Get(relativePath);
        Image? img = tex?.GetImage();
        if (img is not null)
        {
            if (img.IsCompressed())
            {
                img.Decompress();
            }

            if (img.GetFormat() != Image.Format.Rgba8)
            {
                img.Convert(Image.Format.Rgba8);
            }
        }

        _sourceImageCache[relativePath] = img;
        return img;
    }

    private static (float X0, float Y0, float X1, float Y1) GetSafeRect(byte relativeSeat, TileSpritePose pose) =>
        (relativeSeat, pose) switch
        {
            (0, TileSpritePose.Standing) => (0.10f, 0.25f, 0.90f, 0.93f),
            (1 or 3, TileSpritePose.Standing or TileSpritePose.Flat) => (0.09f, 0.06f, 0.91f, 0.62f),
            _ => (0.10f, 0.06f, 0.90f, 0.72f),
        };
}
