using System;
using System.Collections.Generic;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;

namespace Mahjong.Client.View;

/// <summary>技能触发特效种类（纯表现层）。</summary>
public enum SkillFxKind : byte
{
    /// <summary>碰。</summary>
    Pong = 0,

    /// <summary>杠（明杠/暗杠/补杠）。</summary>
    Kong = 1,

    /// <summary>自摸/胡。</summary>
    Win = 2,
}

/// <summary>
/// 对局纯表现层动效队列：驱动技能触发特效（碰/杠/自摸）与音效/语音联动。
/// 不引用 <c>GameSession</c> / <c>TcpSessionHost</c>，不阻塞逻辑 tick 与网络收发；
/// 支持快进/追帧 <see cref="FlushImmediate"/> 与跨局/退出 <see cref="KillAllTweens"/> 彻底复位。
/// </summary>
public sealed class TableAnimationQueue
{
    private const float SkillInSeconds = 0.15f;
    private const float SkillHoldSeconds = 0.30f;
    private const float SkillOutSeconds = 0.15f;
    private const float SkillStartScale = 1.8f;
    private const float SkillEndScale = 1.3f;

    private static readonly Vector2 SkillFxSize = new(140, 140);

    private static readonly Vector2[] SkillAnchorFactors =
    [
        new(0.50f, 0.72f), // 0: 自己（下）
        new(0.78f, 0.48f), // 1: 下家（右）
        new(0.50f, 0.22f), // 2: 对家（上）
        new(0.22f, 0.48f), // 3: 上家（左）
    ];

    private readonly Control _skillLayer;
    private readonly TileTextureCatalog _textures;
    private readonly List<Tween> _activeTweens = [];

    /// <summary>构造纯表现层动效队列。</summary>
    /// <param name="skillLayer">挂在 <c>BoardRoot</c> 下的全屏透明特效层。</param>
    /// <param name="textures">共享贴图缓存。</param>
    public TableAnimationQueue(Control skillLayer, TileTextureCatalog textures)
    {
        ArgumentNullException.ThrowIfNull(skillLayer);
        ArgumentNullException.ThrowIfNull(textures);
        _skillLayer = skillLayer;
        _textures = textures;
    }

    /// <summary>是否处于抑制动效与语音状态（如回放高倍速或追帧）。</summary>
    public bool Suppressed { get; set; }

    /// <summary>播放选牌音效。</summary>
    public void PlaySelectSfx()
    {
        if (!Suppressed)
        {
            AudioManager.Instance?.PlaySfx(SfxKind.SelectTile);
        }
    }

    /// <summary>播放弃牌音效与牌名语音。</summary>
    public void PlayDiscardAudio(TileType type)
    {
        if (Suppressed || type.Id == TileType.UnknownId)
        {
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Discard);
        AudioManager.Instance?.PlayTileVoice(type);
    }

    /// <summary>在指定相对座位上方播放碰/杠/自摸技能特效，并联动对应技能语音。</summary>
    public void PlaySkillFx(byte relativeSeat, SkillFxKind kind)
    {
        if (Suppressed || relativeSeat >= SkillAnchorFactors.Length)
        {
            return;
        }

        (string mainPath, string fadePath, SkillVoiceKind voice) = kind switch
        {
            SkillFxKind.Pong => ("art/skills/ui_Pong.png", "art/skills/ui_pong_fade.png", SkillVoiceKind.Pong),
            SkillFxKind.Kong => ("art/skills/ui_Kong.png", "art/skills/ui_kong_fade.png", SkillVoiceKind.Kong),
            _ => ("art/skills/ui_Self_Drawn.png", "art/skills/ui_self_drawn_fade.png", SkillVoiceKind.Win),
        };

        AudioManager.Instance?.PlaySkillVoice(voice);

        Texture2D? mainTex = _textures.Get(mainPath);
        Texture2D? fadeTex = _textures.Get(fadePath);
        if (mainTex is null && fadeTex is null)
        {
            return;
        }

        var container = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Size = SkillFxSize,
            PivotOffset = SkillFxSize * 0.5f,
            Scale = new Vector2(SkillStartScale, SkillStartScale),
            Modulate = new Color(1f, 1f, 1f, 0f),
        };

        if (fadeTex is not null)
        {
            var fadeSprite = new TextureRect
            {
                Texture = fadeTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Modulate = new Color(1f, 1f, 1f, 0.72f),
            };
            container.AddChild(fadeSprite);
            fadeSprite.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        }

        if (mainTex is not null)
        {
            var mainSprite = new TextureRect
            {
                Texture = mainTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            container.AddChild(mainSprite);
            mainSprite.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        }

        Vector2 anchor = SkillAnchorFactors[relativeSeat];
        Vector2 layerSize = _skillLayer.Size;
        if (layerSize.X <= 1f || layerSize.Y <= 1f)
        {
            layerSize = new Vector2(1280f, 720f);
        }

        container.Position = new Vector2(
            (layerSize.X * anchor.X) - (SkillFxSize.X * 0.5f),
            (layerSize.Y * anchor.Y) - (SkillFxSize.Y * 0.5f));
        _skillLayer.AddChild(container);

        Tween tween = container.CreateTween();
        tween.SetParallel(true);
        tween.TweenProperty(container, "scale", Vector2.One, SkillInSeconds)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        tween.TweenProperty(container, "modulate:a", 1f, SkillInSeconds)
            .SetTrans(Tween.TransitionType.Quad)
            .SetEase(Tween.EaseType.Out);

        tween.Chain().SetParallel(false);
        tween.TweenInterval(SkillHoldSeconds);

        tween.Chain().SetParallel(true);
        tween.TweenProperty(container, "scale", new Vector2(SkillEndScale, SkillEndScale), SkillOutSeconds)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.In);
        tween.TweenProperty(container, "modulate:a", 0f, SkillOutSeconds)
            .SetTrans(Tween.TransitionType.Quad)
            .SetEase(Tween.EaseType.In);

        tween.Chain().TweenCallback(Callable.From(() =>
        {
            _activeTweens.Remove(tween);
            if (GodotObject.IsInstanceValid(container))
            {
                container.QueueFree();
            }
        }));

        _activeTweens.Add(tween);
        container.TreeExiting += () =>
        {
            _activeTweens.Remove(tween);
            if (GodotObject.IsInstanceValid(tween) && tween.IsRunning())
            {
                tween.Kill();
            }
        };
    }

    /// <summary>瞬间完成并清理全部在途特效（回放高倍速 / 追帧保护）。</summary>
    public void FlushImmediate() => KillAllTweens();

    /// <summary>彻底终止全部在途 <see cref="Tween"/> 并清空特效节点（跨局复位 / 退出场景）。</summary>
    public void KillAllTweens()
    {
        for (int index = _activeTweens.Count - 1; index >= 0; index--)
        {
            Tween tween = _activeTweens[index];
            if (GodotObject.IsInstanceValid(tween))
            {
                tween.Kill();
            }
        }

        _activeTweens.Clear();
        if (!GodotObject.IsInstanceValid(_skillLayer))
        {
            return;
        }

        foreach (Node child in _skillLayer.GetChildren())
        {
            _skillLayer.RemoveChild(child);
            child.QueueFree();
        }
    }
}
