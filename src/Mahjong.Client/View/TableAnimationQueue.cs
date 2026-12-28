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

    /// <summary>抢杠胡。</summary>
    RobKong = 3,
}

/// <summary>对局事件中央横幅种类（纯表现层，经 FIFO 动效队列串行播放）。</summary>
public enum TableBannerKind : byte
{
    /// <summary>首轮跟庄（四家连打同牌，庄家赔三家）。</summary>
    FollowDiscard = 0,

    /// <summary>十二张落地承包锁定（第 4 副明副露落地）。</summary>
    TwelveCardsLanded = 1,
}

/// <summary>庄家确定与交接动效种类（纯表现层）。</summary>
public enum BankerAnimMode : byte
{
    /// <summary>第 1 局定庄：从场外上方飞入中央停顿，再抛物线飞往庄家头像。</summary>
    FirstRound = 0,

    /// <summary>第 2–8 局换庄：从旧庄家抛物线飞向新庄家。</summary>
    Transfer = 1,

    /// <summary>第 2–8 局连庄：原地弹跳、金环扩散并短暂浮出连庄提示。</summary>
    Retain = 2,
}

/// <summary>
/// 对局纯表现层动效队列：驱动狂放国风飞白书法技能特效与音效/语音联动。
/// 四种技能拥有完全独立的动作签名并全部锚定在触发者/赢家座位偏内侧：
/// 碰=左右双弧夹击对撞；杠=天降雷霆重砸；自摸=祥瑞鎏金庆典；抢杠=猩红雷霆截杀。
/// 不引用 <c>GameSession</c> / <c>TcpSessionHost</c>，支持快进 <see cref="FlushImmediate"/> 与 <see cref="KillAllTweens"/> 彻底复位。
/// </summary>
public sealed class TableAnimationQueue
{
    private const float DiscardVoiceDelaySeconds = 0.15f;
    private const string BankerTexturePath = "art/ui/ui_blanker.png";
    private const string RingTexturePath = "art/skills/fx_ring.png";
    private const string GlowTexturePath = "art/skills/fx_glow.png";
    private const string SparkTexturePath = "art/skills/fx_spark.png";
    private const string SunburstTexturePath = "art/skills/fx_sunburst.png";
    private const string SlashTexturePath = "art/skills/fx_slash.png";
    private const string LightningTexturePath = "art/skills/fx_lightning.png";
    private const string PillarTexturePath = "art/skills/fx_pillar.png";

    private static readonly Vector2 FallbackSkillFxSize = new(180, 180);

    // 略微内收的四座锚点，确保大尺寸特效在任一座位上都不被裁边，且一眼看清归属。
    private static readonly Vector2[] SkillAnchorFactors =
    [
        new(0.50f, 0.68f), // 0: 自己（下）
        new(0.74f, 0.48f), // 1: 下家（右）
        new(0.50f, 0.26f), // 2: 对家（上）
        new(0.26f, 0.48f), // 3: 上家（左）
    ];

    private readonly Control _skillLayer;
    private readonly TileTextureCatalog _textures;
    private readonly List<Tween> _activeTweens = [];
    private readonly Queue<Action> _fxQueue = [];
    private bool _isPlayingQueuedFx;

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

    /// <summary>播放发牌音效。</summary>
    public void PlayDealSfx()
    {
        if (!Suppressed)
        {
            AudioManager.Instance?.PlaySfx(SfxKind.GameDeal);
        }
    }

    /// <summary>播放开局音效。</summary>
    public void PlayOpeningSfx()
    {
        if (!Suppressed)
        {
            AudioManager.Instance?.PlaySfx(SfxKind.Opening);
        }
    }

    /// <summary>播放局末摊牌/揭示手牌音效，支持延迟以错开胡牌语音。</summary>
    public void PlayRevealHandSfx(float delaySeconds = 0f)
    {
        if (Suppressed)
        {
            return;
        }

        if (delaySeconds <= 0f)
        {
            AudioManager.Instance?.PlaySfx(SfxKind.CardDown);
            return;
        }

        ScheduleDelayedAction(delaySeconds, () =>
        {
            if (!Suppressed)
            {
                AudioManager.Instance?.PlaySfx(SfxKind.CardDown);
            }
        });
    }

    /// <summary>播放弃牌音效并在 0.15s 后播报牌名语音。</summary>
    public void PlayDiscardAudio(TileType type, string? voiceGender = null)
    {
        if (Suppressed || type.Id == TileType.UnknownId)
        {
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Discard);
        ScheduleDelayedAction(DiscardVoiceDelaySeconds, () =>
        {
            if (!Suppressed)
            {
                AudioManager.Instance?.PlayTileVoice(type, voiceGender);
            }
        });
    }

    private void ScheduleDelayedAction(float delaySeconds, Action callback)
    {
        if (!GodotObject.IsInstanceValid(_skillLayer))
        {
            return;
        }

        Tween tween = _skillLayer.CreateTween();
        _activeTweens.Add(tween);
        tween.TweenInterval(delaySeconds);
        tween.TweenCallback(Callable.From(() =>
        {
            _activeTweens.Remove(tween);
            callback();
        }));
    }

    /// <summary>在触发者/赢家座位锚点上播放对应技能的独立动作签名特效，并联动语音（经 FIFO 队列串行播放）。</summary>
    public void PlaySkillFx(byte relativeSeat, SkillFxKind kind, string? voiceGender = null)
    {
        if (Suppressed || relativeSeat >= SkillAnchorFactors.Length)
        {
            return;
        }

        EnqueueFx(() => StartSkillFxImmediate(relativeSeat, kind, voiceGender));
    }

    /// <summary>在牌桌中央播放局势提醒横幅（左进淡入 → 停留 → 右出淡出，经 FIFO 队列串行播放）。</summary>
    public void PlayTableBanner(TableBannerKind kind, string subtitle)
    {
        if (Suppressed)
        {
            return;
        }

        EnqueueFx(() => StartTableBannerImmediate(kind, subtitle));
    }

    private void EnqueueFx(Action starter)
    {
        _fxQueue.Enqueue(starter);
        TryStartNextQueuedFx();
    }

    private void TryStartNextQueuedFx()
    {
        if (_isPlayingQueuedFx || _fxQueue.Count == 0)
        {
            return;
        }

        if (Suppressed || !GodotObject.IsInstanceValid(_skillLayer))
        {
            _fxQueue.Clear();
            return;
        }

        _isPlayingQueuedFx = true;
        Action next = _fxQueue.Dequeue();
        next();
    }

    private void CompleteQueuedFx()
    {
        _isPlayingQueuedFx = false;
        TryStartNextQueuedFx();
    }

    private void StartSkillFxImmediate(byte relativeSeat, SkillFxKind kind, string? voiceGender)
    {
        if (Suppressed || relativeSeat >= SkillAnchorFactors.Length || !GodotObject.IsInstanceValid(_skillLayer))
        {
            CompleteQueuedFx();
            return;
        }

        (string mainPath, SkillVoiceKind voice, float targetHeight, float totalSeconds) = kind switch
        {
            SkillFxKind.Pong => ("art/skills/ui_Pong.png", SkillVoiceKind.Pong, 188f, 1.35f),
            SkillFxKind.Kong => ("art/skills/ui_Kong.png", SkillVoiceKind.Kong, 208f, 1.55f),
            SkillFxKind.RobKong => ("art/skills/ui_Rob_Kong.png", SkillVoiceKind.Win, 220f, 2.20f),
            _ => ("art/skills/ui_Self_Drawn.png", SkillVoiceKind.Win, 220f, 2.15f),
        };

        AudioManager.Instance?.PlaySkillVoice(voice, voiceGender);

        Texture2D? mainTex = _textures.Get(mainPath);
        if (mainTex is null)
        {
            CompleteQueuedFx();
            return;
        }

        float texH = Math.Max(1f, mainTex.GetHeight());
        float aspect = Math.Max(0.2f, mainTex.GetWidth() / texH);
        Vector2 fxSize = new(targetHeight * aspect, targetHeight);
        if (fxSize.X <= 1f || fxSize.Y <= 1f)
        {
            fxSize = FallbackSkillFxSize;
        }

        Vector2 layerSize = _skillLayer.Size;
        if (layerSize.X <= 1f || layerSize.Y <= 1f)
        {
            layerSize = new Vector2(1280f, 720f);
        }

        Vector2 anchor = SkillAnchorFactors[relativeSeat];
        Vector2 center = new(layerSize.X * anchor.X, layerSize.Y * anchor.Y);

        var fxRoot = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Position = Vector2.Zero,
            Size = layerSize,
        };
        _skillLayer.AddChild(fxRoot);

        var container = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Size = fxSize,
            PivotOffset = fxSize * 0.5f,
            Position = center - (fxSize * 0.5f),
        };
        fxRoot.AddChild(container);

        var ownedTweens = new List<Tween>(32);
        var addMat = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add };

        switch (kind)
        {
            case SkillFxKind.Pong:
                PlayPongTwinClash(container, mainTex, fxSize, addMat, totalSeconds, ownedTweens);
                break;
            case SkillFxKind.Kong:
                PlayKongThunderSlam(fxRoot, container, mainTex, fxSize, addMat, totalSeconds, ownedTweens);
                break;
            case SkillFxKind.RobKong:
                PlayRobKongAmbush(fxRoot, container, mainTex, fxSize, addMat, totalSeconds, ownedTweens);
                break;
            default:
                PlayWinCelebration(container, mainTex, fxSize, addMat, totalSeconds, ownedTweens);
                break;
        }

        bool advanced = false;
        Tween advanceTween = fxRoot.CreateTween();
        advanceTween.TweenInterval(totalSeconds);
        advanceTween.TweenCallback(Callable.From(() =>
        {
            if (advanced)
            {
                return;
            }

            advanced = true;
            _activeTweens.Remove(advanceTween);
            CompleteQueuedFx();
        }));
        TrackTween(advanceTween, ownedTweens);

        // 总生命周期收尾：清理所有关联 tween 与根节点。
        Tween cleanupTween = fxRoot.CreateTween();
        cleanupTween.TweenInterval(totalSeconds + 0.40f);
        cleanupTween.TweenCallback(Callable.From(() =>
        {
            for (int index = 0; index < ownedTweens.Count; index++)
            {
                _activeTweens.Remove(ownedTweens[index]);
            }

            ownedTweens.Clear();
            if (GodotObject.IsInstanceValid(fxRoot))
            {
                fxRoot.QueueFree();
            }
        }));
        TrackTween(cleanupTween, ownedTweens);

        fxRoot.TreeExiting += () =>
        {
            for (int index = 0; index < ownedTweens.Count; index++)
            {
                Tween tween = ownedTweens[index];
                _activeTweens.Remove(tween);
                if (GodotObject.IsInstanceValid(tween) && tween.IsRunning())
                {
                    tween.Kill();
                }
            }

            ownedTweens.Clear();
        };
    }

    private void StartTableBannerImmediate(TableBannerKind kind, string subtitle)
    {
        if (Suppressed || !GodotObject.IsInstanceValid(_skillLayer))
        {
            CompleteQueuedFx();
            return;
        }

        (string texPath, float targetHeight) = kind switch
        {
            TableBannerKind.FollowDiscard => ("art/skills/ui_Follow_Discard.png", 162f),
            _ => ("art/skills/ui_Twelve_Cards.png", 174f),
        };

        Texture2D? mainTex = _textures.Get(texPath);
        if (mainTex is null)
        {
            CompleteQueuedFx();
            return;
        }

        Vector2 layerSize = _skillLayer.Size;
        if (layerSize.X <= 1f || layerSize.Y <= 1f)
        {
            layerSize = new Vector2(1280f, 720f);
        }

        float texH = Math.Max(1f, mainTex.GetHeight());
        float aspect = Math.Max(0.2f, mainTex.GetWidth() / texH);
        Vector2 wordSize = new(targetHeight * aspect, targetHeight);
        float ribbonHeight = string.IsNullOrWhiteSpace(subtitle) ? 0f : 34f;
        float ribbonGap = ribbonHeight > 0f ? 8f : 0f;
        float containerWidth = Math.Max(wordSize.X + 48f, 380f);
        float containerHeight = wordSize.Y + ribbonGap + ribbonHeight;
        Vector2 containerSize = new(containerWidth, containerHeight);

        Vector2 center = new(layerSize.X * 0.50f, layerSize.Y * 0.44f);
        Vector2 restPos = center - (containerSize * 0.5f);

        const float wordEnterSec = 0.24f;
        const float wordHoldSec = 1.08f;
        const float wordExitSec = 0.24f;
        const float wordSlideIn = 200f;
        const float wordDriftHalf = 14f;
        const float wordSlideOut = 210f;

        const float ribbonEnterDelay = 0.10f;
        const float ribbonEnterSec = 0.24f;
        const float ribbonHoldSec = 1.04f;
        const float ribbonExitSec = 0.24f;
        const float ribbonSlideIn = 130f;
        const float ribbonDriftHalf = 10f;
        const float ribbonSlideOut = 150f;

        const float totalSeconds = 1.65f;

        AudioManager.Instance?.PlaySfx(
            kind == TableBannerKind.FollowDiscard ? SfxKind.FollowDiscard : SfxKind.TwelveCards);

        var fxRoot = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Position = Vector2.Zero,
            Size = layerSize,
        };
        _skillLayer.AddChild(fxRoot);

        var container = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Size = containerSize,
            Position = restPos,
        };
        fxRoot.AddChild(container);

        float spriteRestX = (containerWidth - wordSize.X) * 0.5f;
        var sprite = CreateSkillSprite(mainTex, wordSize);
        sprite.Position = new Vector2(spriteRestX - wordSlideIn, 0f);
        sprite.Modulate = new Color(1f, 1f, 1f, 0f);
        container.AddChild(sprite);

        var ownedTweens = new List<Tween>(6);
        Tween wordMoveTween = fxRoot.CreateTween();
        wordMoveTween.TweenProperty(sprite, "position:x", spriteRestX - wordDriftHalf, wordEnterSec)
            .SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
        wordMoveTween.TweenProperty(sprite, "position:x", spriteRestX + wordDriftHalf, wordHoldSec)
            .SetTrans(Tween.TransitionType.Linear);
        wordMoveTween.TweenProperty(sprite, "position:x", spriteRestX + wordSlideOut, wordExitSec)
            .SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.In);
        TrackTween(wordMoveTween, ownedTweens);

        Tween wordFadeTween = fxRoot.CreateTween();
        wordFadeTween.TweenProperty(sprite, "modulate:a", 1f, wordEnterSec)
            .SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
        wordFadeTween.TweenInterval(wordHoldSec);
        wordFadeTween.TweenProperty(sprite, "modulate:a", 0f, wordExitSec)
            .SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.In);
        TrackTween(wordFadeTween, ownedTweens);

        if (ribbonHeight > 0f)
        {
            float ribbonY = wordSize.Y + ribbonGap;
            var ribbonRoot = new Control
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Position = new Vector2(-ribbonSlideIn, ribbonY),
                Size = new Vector2(containerWidth, ribbonHeight),
                Modulate = new Color(1f, 1f, 1f, 0f),
            };
            container.AddChild(ribbonRoot);

            var ribbonBg = new ColorRect
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Color = new Color(0.08f, 0.05f, 0.05f, 0.78f),
                Position = Vector2.Zero,
                Size = new Vector2(containerWidth, ribbonHeight),
            };
            ribbonRoot.AddChild(ribbonBg);

            var topLine = new ColorRect
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Color = new Color(0.84f, 0.67f, 0.34f, 0.78f),
                Position = Vector2.Zero,
                Size = new Vector2(containerWidth, 1.5f),
            };
            ribbonRoot.AddChild(topLine);

            var bottomLine = new ColorRect
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Color = new Color(0.84f, 0.67f, 0.34f, 0.78f),
                Position = new Vector2(0f, ribbonHeight - 1.5f),
                Size = new Vector2(containerWidth, 1.5f),
            };
            ribbonRoot.AddChild(bottomLine);

            var label = new Label
            {
                Text = subtitle,
                MouseFilter = Control.MouseFilterEnum.Ignore,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Position = new Vector2(8f, 0f),
                Size = new Vector2(containerWidth - 16f, ribbonHeight),
                Modulate = new Color(0.98f, 0.92f, 0.76f, 1f),
            };
            label.AddThemeFontSizeOverride("font_size", 18);
            UiFont.Apply(label);
            ribbonRoot.AddChild(label);

            // 副标题条比主大字晚 0.10s 入场、晚 0.06s 退场，制造错峰冲击感。
            Tween ribbonMoveTween = fxRoot.CreateTween();
            ribbonMoveTween.TweenInterval(ribbonEnterDelay);
            ribbonMoveTween.TweenProperty(ribbonRoot, "position:x", -ribbonDriftHalf, ribbonEnterSec)
                .SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
            ribbonMoveTween.TweenProperty(ribbonRoot, "position:x", ribbonDriftHalf, ribbonHoldSec)
                .SetTrans(Tween.TransitionType.Linear);
            ribbonMoveTween.TweenProperty(ribbonRoot, "position:x", ribbonSlideOut, ribbonExitSec)
                .SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.In);
            TrackTween(ribbonMoveTween, ownedTweens);

            Tween ribbonFadeTween = fxRoot.CreateTween();
            ribbonFadeTween.TweenInterval(ribbonEnterDelay);
            ribbonFadeTween.TweenProperty(ribbonRoot, "modulate:a", 1f, ribbonEnterSec)
                .SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
            ribbonFadeTween.TweenInterval(ribbonHoldSec);
            ribbonFadeTween.TweenProperty(ribbonRoot, "modulate:a", 0f, ribbonExitSec)
                .SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.In);
            TrackTween(ribbonFadeTween, ownedTweens);
        }

        bool advanced = false;
        Tween advanceTween = fxRoot.CreateTween();
        advanceTween.TweenInterval(totalSeconds);
        advanceTween.TweenCallback(Callable.From(() =>
        {
            if (advanced)
            {
                return;
            }

            advanced = true;
            _activeTweens.Remove(advanceTween);
            CompleteQueuedFx();
        }));
        TrackTween(advanceTween, ownedTweens);

        Tween cleanupTween = fxRoot.CreateTween();
        cleanupTween.TweenInterval(totalSeconds + 0.05f);
        cleanupTween.TweenCallback(Callable.From(() =>
        {
            for (int index = 0; index < ownedTweens.Count; index++)
            {
                _activeTweens.Remove(ownedTweens[index]);
            }

            ownedTweens.Clear();
            if (GodotObject.IsInstanceValid(fxRoot))
            {
                fxRoot.QueueFree();
            }
        }));
        TrackTween(cleanupTween, ownedTweens);

        fxRoot.TreeExiting += () =>
        {
            for (int index = 0; index < ownedTweens.Count; index++)
            {
                Tween tween = ownedTweens[index];
                _activeTweens.Remove(tween);
                if (GodotObject.IsInstanceValid(tween) && tween.IsRunning())
                {
                    tween.Kill();
                }
            }

            ownedTweens.Clear();
        };
    }

    /// <summary>碰（1.35s）— 左右双弧夹击对撞 + 翠玉碎星 + 弹开驻留。</summary>
    private void PlayPongTwinClash(
        Control container,
        Texture2D mainTex,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float totalSeconds,
        List<Tween> ownedTweens)
    {
        Color emerald = new(0.28f, 0.96f, 0.70f, 1f);
        Color jadeGold = new(1.00f, 0.90f, 0.42f, 1f);
        const float ClashTime = 0.14f;
        const float ExitSeconds = 0.28f;
        float exitStart = totalSeconds - ExitSeconds;
        float maxDim = Math.Max(fxSize.X, fxSize.Y);

        // 左右两道飞弧从 ±260px 高速向中心夹击对撞
        if (_textures.Get(SlashTexturePath) is { } slashTex)
        {
            for (int side = -1; side <= 1; side += 2)
            {
                var arcSize = new Vector2(210f, 96f);
                var arc = CreateSkillSprite(slashTex, arcSize);
                arc.Material = addMat;
                arc.PivotOffset = arcSize * 0.5f;
                Vector2 startPos = (fxSize - arcSize) * 0.5f + new Vector2(side * 260f, 0f);
                Vector2 endPos = (fxSize - arcSize) * 0.5f;
                arc.Position = startPos;
                arc.Scale = new Vector2(0.85f, 1.35f);
                arc.Modulate = new Color(emerald.R, emerald.G, emerald.B, 0.95f);
                container.AddChild(arc);

                Tween t = arc.CreateTween();
                t.SetParallel(true);
                t.TweenProperty(arc, "position:x", endPos.X, ClashTime)
                    .SetTrans(Tween.TransitionType.Cubic)
                    .SetEase(Tween.EaseType.In);
                t.TweenProperty(arc, "scale:x", 1.8f, ClashTime)
                    .SetTrans(Tween.TransitionType.Cubic)
                    .SetEase(Tween.EaseType.In);
                t.Chain().SetParallel(false);
                t.TweenProperty(arc, "modulate:a", 0f, 0.16f)
                    .SetTrans(Tween.TransitionType.Sine)
                    .SetEase(Tween.EaseType.Out);
                TrackTween(t, ownedTweens);
            }

            // 撞击瞬间爆开的脆爽横向震波
            SpawnSlashBurst(container, slashTex, fxSize, addMat, maxDim * 1.45f, 110f, 0f, jadeGold, ClashTime, 0.34f, ownedTweens);
        }

        SpawnGlow(container, fxSize, addMat, maxDim * 1.45f, emerald, ClashTime, exitStart, ExitSeconds, ownedTweens);
        SpawnRings(container, fxSize, addMat, maxDim * 0.98f, emerald, jadeGold, count: 2, startDelay: ClashTime, stagger: 0.08f, endScale: 2.25f, ownedTweens);
        SpawnBurstSparks(container, fxSize, addMat, count: 20, startDelay: ClashTime, primary: jadeGold, secondary: emerald, minVel: 140f, maxVel: 310f, lifetime: 0.85f, ownedTweens);

        // 狂草「碰」于对撞瞬间从 0.4x 弹开到 1.15x 再稳落 1.0x
        var hero = CreateSkillSprite(mainTex, fxSize);
        hero.PivotOffset = fxSize * 0.5f;
        hero.Scale = new Vector2(0.40f, 0.40f);
        hero.Modulate = new Color(2.1f, 2.2f, 1.9f, 0f);
        container.AddChild(hero);
        hero.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        Tween scaleTween = hero.CreateTween();
        scaleTween.TweenInterval(ClashTime);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.15f, 1.15f), 0.12f)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, 0.10f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.Out);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.05f, 1.05f), 0.35f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, 0.35f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.10f, 1.10f), ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(scaleTween, ownedTweens);

        Tween modTween = hero.CreateTween();
        modTween.TweenInterval(ClashTime);
        modTween.TweenProperty(hero, "modulate", new Color(1.9f, 2.0f, 1.7f, 1f), 0.06f);
        modTween.TweenProperty(hero, "modulate", Colors.White, 0.16f);
        modTween.TweenInterval(Math.Max(0.25f, exitStart - ClashTime - 0.22f));
        modTween.TweenProperty(hero, "modulate:a", 0f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(modTween, ownedTweens);

        Tween posTween = hero.CreateTween();
        posTween.TweenInterval(exitStart);
        posTween.TweenProperty(hero, "position:y", -18f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(posTween, ownedTweens);
    }

    /// <summary>杠（1.55s）— 天降金色雷霆 + 高空重砸挤压 + 冲天金柱 + 3px 震屏。</summary>
    private void PlayKongThunderSlam(
        Control fxRoot,
        Control container,
        Texture2D mainTex,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float totalSeconds,
        List<Tween> ownedTweens)
    {
        Color gold = new(1.00f, 0.78f, 0.18f, 1f);
        Color amber = new(1.00f, 0.45f, 0.14f, 1f);
        const float ImpactTime = 0.14f;
        const float ExitSeconds = 0.28f;
        float exitStart = totalSeconds - ExitSeconds;
        float maxDim = Math.Max(fxSize.X, fxSize.Y);

        // 垂直金色闪电劈下
        SpawnLightning(container, fxSize, addMat, new Vector2(180f, 540f), 0f, gold, new Vector2(0f, -110f), 0.00f, 0.28f, ownedTweens);

        // 冲天金柱
        SpawnPillar(container, fxSize, addMat, new Vector2(210f, 520f), gold, ImpactTime, exitStart, ExitSeconds, ownedTweens);
        SpawnGlow(container, fxSize, addMat, maxDim * 1.65f, gold, ImpactTime, exitStart, ExitSeconds, ownedTweens);
        SpawnRings(container, fxSize, addMat, maxDim * 1.05f, gold, amber, count: 3, startDelay: ImpactTime, stagger: 0.08f, endScale: 2.55f, ownedTweens);
        SpawnBurstSparks(container, fxSize, addMat, count: 28, startDelay: ImpactTime, primary: gold, secondary: amber, minVel: 160f, maxVel: 340f, lifetime: 0.92f, ownedTweens);
        SpawnDriftParticles(container, fxSize, addMat, count: 12, startDelay: ImpactTime, color: gold, gravityY: -55f, radius: 95f, lifetime: 1.35f, ownedTweens);
        SpawnShake(fxRoot, startDelay: ImpactTime, amplitude: 3f, duration: 0.16f, ownedTweens);

        // 狂草「杠」从 y-220 垂直重砸落地并做挤压回弹
        var hero = CreateSkillSprite(mainTex, fxSize);
        hero.PivotOffset = fxSize * 0.5f;
        hero.Position = new Vector2(0f, -220f);
        hero.Scale = new Vector2(1.60f, 1.60f);
        hero.Modulate = new Color(2.1f, 2.0f, 1.5f, 0f);
        container.AddChild(hero);
        hero.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        Tween posTween = hero.CreateTween();
        posTween.TweenProperty(hero, "position:y", 0f, ImpactTime)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.In);
        posTween.TweenInterval(Math.Max(0.25f, exitStart - ImpactTime));
        posTween.TweenProperty(hero, "position:y", -18f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(posTween, ownedTweens);

        Tween scaleTween = hero.CreateTween();
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.22f, 0.82f), ImpactTime)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.In);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, 0.14f)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.06f, 1.06f), 0.42f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, 0.42f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.12f, 1.12f), ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(scaleTween, ownedTweens);

        Tween modTween = hero.CreateTween();
        modTween.TweenProperty(hero, "modulate", new Color(2.2f, 2.0f, 1.5f, 1f), 0.08f);
        modTween.TweenInterval(ImpactTime - 0.08f);
        modTween.TweenProperty(hero, "modulate", Colors.White, 0.18f);
        modTween.TweenInterval(Math.Max(0.25f, exitStart - ImpactTime - 0.18f));
        modTween.TweenProperty(hero, "modulate:a", 0f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(modTween, ownedTweens);
    }

    /// <summary>自摸（2.15s，赢家座位原地爆发）— 冲天金柱 + 旋转金阳 + 金红双色烟花 + 飘落星雨。</summary>
    private void PlayWinCelebration(
        Control container,
        Texture2D mainTex,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float totalSeconds,
        List<Tween> ownedTweens)
    {
        Color gold = new(1.00f, 0.78f, 0.22f, 1f);
        Color vermilion = new(1.00f, 0.34f, 0.22f, 1f);
        const float SlamTime = 0.22f;
        const float ExitSeconds = 0.28f;
        float exitStart = totalSeconds - ExitSeconds;
        float maxDim = Math.Max(fxSize.X, fxSize.Y);

        SpawnPillar(container, fxSize, addMat, new Vector2(240f, 540f), gold, 0.04f, exitStart, ExitSeconds, ownedTweens);
        SpawnSunburst(container, fxSize, addMat, maxDim * 1.95f, gold, totalSeconds, exitStart, ExitSeconds, rotRad: 0.96f, ownedTweens);
        SpawnGlow(container, fxSize, addMat, maxDim * 1.60f, gold, 0.02f, exitStart, ExitSeconds, ownedTweens);
        SpawnRings(container, fxSize, addMat, maxDim * 0.95f, gold, vermilion, count: 3, startDelay: 0.04f, stagger: 0.10f, endScale: 2.35f, ownedTweens);
        SpawnEchoes(container, mainTex, fxSize, count: 2, startDelay: 0.08f, ownedTweens);
        SpawnBurstSparks(container, fxSize, addMat, count: 40, startDelay: 0.06f, primary: gold, secondary: vermilion, minVel: 150f, maxVel: 340f, lifetime: 1.00f, ownedTweens);
        SpawnDriftParticles(container, fxSize, addMat, count: 28, startDelay: 0.12f, color: gold, gravityY: 35f, radius: 140f, lifetime: 1.65f, ownedTweens);

        // 狂草「自摸」白热砸入 + 呼吸驻留
        var hero = CreateSkillSprite(mainTex, fxSize);
        hero.PivotOffset = fxSize * 0.5f;
        hero.Scale = new Vector2(2.30f, 2.30f);
        hero.Modulate = new Color(2.2f, 2.1f, 1.8f, 0f);
        container.AddChild(hero);
        hero.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        float breathHalf = Math.Max(0.25f, (exitStart - SlamTime) * 0.5f);
        Tween scaleTween = hero.CreateTween();
        scaleTween.TweenProperty(hero, "scale", Vector2.One, SlamTime)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.06f, 1.06f), breathHalf)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, breathHalf)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.12f, 1.12f), ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(scaleTween, ownedTweens);

        Tween modTween = hero.CreateTween();
        modTween.TweenProperty(hero, "modulate", new Color(2.0f, 1.9f, 1.5f, 1f), 0.08f);
        modTween.TweenProperty(hero, "modulate", Colors.White, 0.18f);
        modTween.TweenInterval(Math.Max(0.30f, exitStart - 0.26f));
        modTween.TweenProperty(hero, "modulate:a", 0f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(modTween, ownedTweens);

        Tween posTween = hero.CreateTween();
        posTween.TweenInterval(exitStart);
        posTween.TweenProperty(hero, "position:y", -18f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(posTween, ownedTweens);
    }

    /// <summary>抢杠（2.20s，赢家座位原地爆发）— 斜向猩红雷霆截杀 + 倾斜重砸 + 5px 震屏。</summary>
    private void PlayRobKongAmbush(
        Control fxRoot,
        Control container,
        Texture2D mainTex,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float totalSeconds,
        List<Tween> ownedTweens)
    {
        Color crimson = new(1.00f, 0.28f, 0.22f, 1f);
        Color gold = new(1.00f, 0.82f, 0.24f, 1f);
        const float SlamTime = 0.20f;
        const float ExitSeconds = 0.28f;
        float exitStart = totalSeconds - ExitSeconds;
        float maxDim = Math.Max(fxSize.X, fxSize.Y);

        // 斜向猩红雷霆劈裂（-26°）
        SpawnLightning(container, fxSize, addMat, new Vector2(210f, 580f), -0.45f, crimson, new Vector2(-10f, -20f), 0.00f, 0.34f, ownedTweens);
        if (_textures.Get(SlashTexturePath) is { } slashTex)
        {
            SpawnSlashBurst(container, slashTex, fxSize, addMat, maxDim * 1.85f, 130f, -0.32f, crimson, 0.02f, 0.42f, ownedTweens);
            SpawnSlashBurst(container, slashTex, fxSize, addMat, maxDim * 1.55f, 95f, -0.32f, gold, 0.07f, 0.36f, ownedTweens);
        }

        SpawnSunburst(container, fxSize, addMat, maxDim * 1.95f, crimson, totalSeconds, exitStart, ExitSeconds, rotRad: -0.96f, ownedTweens);
        SpawnGlow(container, fxSize, addMat, maxDim * 1.65f, crimson, 0.02f, exitStart, ExitSeconds, ownedTweens);
        SpawnRings(container, fxSize, addMat, maxDim * 0.98f, crimson, gold, count: 3, startDelay: 0.04f, stagger: 0.09f, endScale: 2.50f, ownedTweens);
        SpawnEchoes(container, mainTex, fxSize, count: 2, startDelay: 0.08f, ownedTweens);
        SpawnBurstSparks(container, fxSize, addMat, count: 44, startDelay: 0.05f, primary: crimson, secondary: gold, minVel: 180f, maxVel: 380f, lifetime: 1.00f, ownedTweens);
        SpawnShake(fxRoot, startDelay: 0.05f, amplitude: 5f, duration: 0.22f, ownedTweens);

        // 狂草「抢杠」倾斜 -8° 凌厉重砸，回正至 -1.7° 驻留
        var hero = CreateSkillSprite(mainTex, fxSize);
        hero.PivotOffset = fxSize * 0.5f;
        hero.Scale = new Vector2(2.50f, 2.50f);
        hero.Rotation = -0.14f;
        hero.Modulate = new Color(2.4f, 1.8f, 1.5f, 0f);
        container.AddChild(hero);
        hero.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        float breathHalf = Math.Max(0.25f, (exitStart - SlamTime) * 0.5f);
        Tween scaleTween = hero.CreateTween();
        scaleTween.TweenProperty(hero, "scale", Vector2.One, SlamTime)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.06f, 1.06f), breathHalf)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, breathHalf)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.14f, 1.14f), ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(scaleTween, ownedTweens);

        Tween rotTween = hero.CreateTween();
        rotTween.TweenProperty(hero, "rotation", -0.03f, SlamTime + 0.06f)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        TrackTween(rotTween, ownedTweens);

        Tween modTween = hero.CreateTween();
        modTween.TweenProperty(hero, "modulate", new Color(2.2f, 1.7f, 1.4f, 1f), 0.07f);
        modTween.TweenProperty(hero, "modulate", Colors.White, 0.17f);
        modTween.TweenInterval(Math.Max(0.30f, exitStart - 0.24f));
        modTween.TweenProperty(hero, "modulate:a", 0f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(modTween, ownedTweens);

        Tween posTween = hero.CreateTween();
        posTween.TweenInterval(exitStart);
        posTween.TweenProperty(hero, "position:y", -18f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(posTween, ownedTweens);
    }

    private void SpawnSunburst(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float sunDim,
        Color color,
        float totalSeconds,
        float exitStart,
        float exitSeconds,
        float rotRad,
        List<Tween> ownedTweens)
    {
        if (_textures.Get(SunburstTexturePath) is not { } sunTex)
        {
            return;
        }

        var sunSize = new Vector2(sunDim, sunDim);
        var sun = CreateSkillSprite(sunTex, sunSize);
        sun.Material = addMat;
        sun.PivotOffset = sunSize * 0.5f;
        sun.Position = (fxSize - sunSize) * 0.5f;
        sun.Scale = new Vector2(0.30f, 0.30f);
        sun.Modulate = new Color(color.R, color.G, color.B, 0f);
        container.AddChild(sun);

        Tween s = sun.CreateTween();
        s.TweenProperty(sun, "scale", Vector2.One, 0.22f)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        s.TweenProperty(sun, "scale", new Vector2(1.08f, 1.08f), totalSeconds - 0.22f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.Out);
        TrackTween(s, ownedTweens);

        Tween r = sun.CreateTween();
        r.TweenProperty(sun, "rotation", rotRad, totalSeconds)
            .SetTrans(Tween.TransitionType.Linear);
        TrackTween(r, ownedTweens);

        Tween a = sun.CreateTween();
        a.TweenProperty(sun, "modulate:a", 0.78f, 0.16f);
        a.TweenInterval(Math.Max(0.20f, exitStart - 0.16f));
        a.TweenProperty(sun, "modulate:a", 0f, exitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(a, ownedTweens);
    }

    private void SpawnGlow(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float glowDim,
        Color color,
        float startDelay,
        float exitStart,
        float exitSeconds,
        List<Tween> ownedTweens)
    {
        if (_textures.Get(GlowTexturePath) is not { } glowTex)
        {
            return;
        }

        var glowSize = new Vector2(glowDim, glowDim);
        var glow = CreateSkillSprite(glowTex, glowSize);
        glow.Material = addMat;
        glow.PivotOffset = glowSize * 0.5f;
        glow.Position = (fxSize - glowSize) * 0.5f;
        glow.Scale = new Vector2(0.40f, 0.40f);
        glow.Modulate = new Color(color.R, color.G, color.B, 0f);
        container.AddChild(glow);

        Tween s = glow.CreateTween();
        if (startDelay > 0f)
        {
            s.TweenInterval(startDelay);
        }

        s.TweenProperty(glow, "scale", new Vector2(1.50f, 1.50f), 0.28f)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        s.TweenProperty(glow, "scale", new Vector2(1.22f, 1.22f), 0.42f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        TrackTween(s, ownedTweens);

        Tween a = glow.CreateTween();
        if (startDelay > 0f)
        {
            a.TweenInterval(startDelay);
        }

        a.TweenProperty(glow, "modulate:a", 0.90f, 0.14f);
        a.TweenProperty(glow, "modulate:a", 0.45f, Math.Max(0.20f, exitStart - startDelay - 0.14f));
        a.TweenProperty(glow, "modulate:a", 0f, exitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(a, ownedTweens);
    }

    private void SpawnLightning(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        Vector2 boltSize,
        float rotationRad,
        Color color,
        Vector2 offset,
        float startDelay,
        float duration,
        List<Tween> ownedTweens)
    {
        if (_textures.Get(LightningTexturePath) is not { } boltTex)
        {
            return;
        }

        var bolt = CreateSkillSprite(boltTex, boltSize);
        bolt.Material = addMat;
        bolt.PivotOffset = boltSize * 0.5f;
        bolt.Position = (fxSize - boltSize) * 0.5f + offset;
        bolt.Rotation = rotationRad;
        bolt.Modulate = new Color(2.0f, 1.9f, 1.6f, 0f);
        container.AddChild(bolt);

        Tween t = bolt.CreateTween();
        if (startDelay > 0f)
        {
            t.TweenInterval(startDelay);
        }

        t.TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(bolt))
            {
                bolt.Modulate = new Color(2.0f, 1.9f, 1.7f, 1f);
            }
        }));
        t.TweenProperty(bolt, "modulate", new Color(color.R * 1.4f, color.G * 1.4f, color.B * 1.4f, 0.95f), duration * 0.28f);
        t.TweenProperty(bolt, "modulate:a", 0.35f, duration * 0.18f);
        t.TweenProperty(bolt, "modulate:a", 0.90f, duration * 0.14f);
        t.TweenProperty(bolt, "modulate:a", 0f, duration * 0.40f);
        TrackTween(t, ownedTweens);
    }

    private void SpawnPillar(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        Vector2 pillarSize,
        Color color,
        float startDelay,
        float exitStart,
        float exitSeconds,
        List<Tween> ownedTweens)
    {
        if (_textures.Get(PillarTexturePath) is not { } pillarTex)
        {
            return;
        }

        var pillar = CreateSkillSprite(pillarTex, pillarSize);
        pillar.Material = addMat;
        pillar.PivotOffset = new Vector2(pillarSize.X * 0.5f, pillarSize.Y * 0.78f);
        pillar.Position = (fxSize - pillarSize) * 0.5f + new Vector2(0f, -110f);
        pillar.Scale = new Vector2(1.40f, 0.10f);
        pillar.Modulate = new Color(color.R, color.G, color.B, 0f);
        container.AddChild(pillar);

        Tween s = pillar.CreateTween();
        if (startDelay > 0f)
        {
            s.TweenInterval(startDelay);
        }

        s.Chain().SetParallel(true);
        s.TweenProperty(pillar, "scale:y", 1.55f, 0.24f)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        s.TweenProperty(pillar, "scale:x", 0.42f, 0.55f)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        TrackTween(s, ownedTweens);

        Tween a = pillar.CreateTween();
        if (startDelay > 0f)
        {
            a.TweenInterval(startDelay);
        }

        a.TweenProperty(pillar, "modulate:a", 0.85f, 0.10f);
        a.TweenProperty(pillar, "modulate:a", 0.35f, Math.Max(0.20f, exitStart - startDelay - 0.10f));
        a.TweenProperty(pillar, "modulate:a", 0f, exitSeconds);
        TrackTween(a, ownedTweens);
    }

    private void SpawnSlashBurst(
        Control container,
        Texture2D slashTex,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float width,
        float height,
        float rotationRad,
        Color color,
        float startDelay,
        float duration,
        List<Tween> ownedTweens)
    {
        var slashSize = new Vector2(width, height);
        var slash = CreateSkillSprite(slashTex, slashSize);
        slash.Material = addMat;
        slash.PivotOffset = slashSize * 0.5f;
        slash.Position = (fxSize - slashSize) * 0.5f;
        slash.Rotation = rotationRad;
        slash.Scale = new Vector2(0.25f, 1.35f);
        slash.Modulate = new Color(color.R, color.G, color.B, 0f);
        container.AddChild(slash);

        Tween t = slash.CreateTween();
        if (startDelay > 0f)
        {
            t.TweenInterval(startDelay);
        }

        t.TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(slash))
            {
                slash.Modulate = new Color(color.R, color.G, color.B, 0.95f);
            }
        }));
        t.Chain().SetParallel(true);
        t.TweenProperty(slash, "scale:x", 2.9f, duration)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        t.TweenProperty(slash, "scale:y", 0.22f, duration)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        t.TweenProperty(slash, "modulate:a", 0f, duration)
            .SetTrans(Tween.TransitionType.Quad)
            .SetEase(Tween.EaseType.In);
        TrackTween(t, ownedTweens);
    }

    private void SpawnRings(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float ringBase,
        Color primary,
        Color secondary,
        int count,
        float startDelay,
        float stagger,
        float endScale,
        List<Tween> ownedTweens)
    {
        if (_textures.Get(RingTexturePath) is not { } ringTex)
        {
            return;
        }

        var ringSize = new Vector2(ringBase, ringBase);
        for (int i = 0; i < count; i++)
        {
            var ring = CreateSkillSprite(ringTex, ringSize);
            ring.Material = addMat;
            ring.PivotOffset = ringSize * 0.5f;
            ring.Position = (fxSize - ringSize) * 0.5f;
            ring.Scale = new Vector2(0.30f, 0.30f);
            Color rc = i % 2 == 0 ? primary : secondary;
            ring.Modulate = new Color(rc.R, rc.G, rc.B, 0f);
            container.AddChild(ring);

            float delay = startDelay + (i * stagger);
            Tween t = ring.CreateTween();
            if (delay > 0f)
            {
                t.TweenInterval(delay);
            }

            t.TweenCallback(Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(ring))
                {
                    ring.Modulate = new Color(rc.R, rc.G, rc.B, 0.95f);
                }
            }));
            t.Chain().SetParallel(true);
            t.TweenProperty(ring, "scale", new Vector2(endScale, endScale), 0.52f)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
            t.TweenProperty(ring, "modulate:a", 0f, 0.52f)
                .SetTrans(Tween.TransitionType.Quad)
                .SetEase(Tween.EaseType.In);
            TrackTween(t, ownedTweens);
        }
    }

    private void SpawnEchoes(
        Control container,
        Texture2D mainTex,
        Vector2 fxSize,
        int count,
        float startDelay,
        List<Tween> ownedTweens)
    {
        for (int i = 0; i < count; i++)
        {
            var echo = CreateSkillSprite(mainTex, fxSize);
            echo.PivotOffset = fxSize * 0.5f;
            echo.Scale = Vector2.One;
            echo.Modulate = new Color(1f, 1f, 1f, 0f);
            container.AddChild(echo);
            echo.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

            float delay = startDelay + (i * 0.11f);
            Tween t = echo.CreateTween();
            t.TweenInterval(delay);
            t.TweenCallback(Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(echo))
                {
                    echo.Modulate = new Color(1f, 1f, 1f, 0.70f - (i * 0.18f));
                }
            }));
            t.Chain().SetParallel(true);
            t.TweenProperty(echo, "scale", new Vector2(1.70f + (i * 0.25f), 1.70f + (i * 0.25f)), 0.42f)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
            t.TweenProperty(echo, "modulate:a", 0f, 0.42f)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.In);
            TrackTween(t, ownedTweens);
        }
    }

    private void SpawnBurstSparks(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        int count,
        float startDelay,
        Color primary,
        Color secondary,
        float minVel,
        float maxVel,
        float lifetime,
        List<Tween> ownedTweens)
    {
        if (count <= 0 || _textures.Get(SparkTexturePath) is not { } sparkTex)
        {
            return;
        }

        var ramp = new Gradient();
        ramp.SetColor(0, new Color(1f, 0.98f, 0.85f, 1f));
        ramp.AddPoint(0.45f, new Color(primary.R, primary.G, primary.B, 0.98f));
        ramp.SetColor(ramp.GetPointCount() - 1, new Color(secondary.R, secondary.G, secondary.B, 0f));

        var sparks = new CpuParticles2D
        {
            Texture = sparkTex,
            Material = addMat,
            Position = fxSize * 0.5f,
            Amount = count,
            Lifetime = lifetime,
            OneShot = true,
            Explosiveness = 0.90f,
            Spread = 180f,
            Direction = Vector2.Up,
            Gravity = new Vector2(0f, 80f),
            InitialVelocityMin = minVel,
            InitialVelocityMax = maxVel,
            ScaleAmountMin = 0.45f,
            ScaleAmountMax = 1.12f,
            ColorRamp = ramp,
            Emitting = false,
        };
        container.AddChild(sparks);

        if (startDelay <= 0f)
        {
            sparks.Emitting = true;
            return;
        }

        Tween t = sparks.CreateTween();
        t.TweenInterval(startDelay);
        t.TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(sparks))
            {
                sparks.Emitting = true;
            }
        }));
        TrackTween(t, ownedTweens);
    }

    private void SpawnDriftParticles(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        int count,
        float startDelay,
        Color color,
        float gravityY,
        float radius,
        float lifetime,
        List<Tween> ownedTweens)
    {
        if (count <= 0 || _textures.Get(SparkTexturePath) is not { } sparkTex)
        {
            return;
        }

        var ramp = new Gradient();
        ramp.SetColor(0, new Color(1f, 0.96f, 0.72f, 0f));
        ramp.AddPoint(0.25f, new Color(1f, 0.92f, 0.55f, 0.95f));
        ramp.AddPoint(0.70f, new Color(color.R, color.G, color.B, 0.82f));
        ramp.SetColor(ramp.GetPointCount() - 1, new Color(color.R, color.G, color.B, 0f));

        var drift = new CpuParticles2D
        {
            Texture = sparkTex,
            Material = addMat,
            Position = fxSize * 0.5f,
            Amount = count,
            Lifetime = lifetime,
            OneShot = true,
            Explosiveness = 0.35f,
            EmissionShape = CpuParticles2D.EmissionShapeEnum.Sphere,
            EmissionSphereRadius = radius,
            Spread = 180f,
            Direction = Vector2.Up,
            Gravity = new Vector2(0f, gravityY),
            InitialVelocityMin = 20f,
            InitialVelocityMax = 75f,
            ScaleAmountMin = 0.32f,
            ScaleAmountMax = 0.78f,
            ColorRamp = ramp,
            Emitting = false,
        };
        container.AddChild(drift);

        if (startDelay <= 0f)
        {
            drift.Emitting = true;
            return;
        }

        Tween t = drift.CreateTween();
        t.TweenInterval(startDelay);
        t.TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(drift))
            {
                drift.Emitting = true;
            }
        }));
        TrackTween(t, ownedTweens);
    }

    private void SpawnShake(Control target, float startDelay, float amplitude, float duration, List<Tween> ownedTweens)
    {
        int steps = Math.Max(4, (int)(duration / 0.035f));
        float stepSec = duration / steps;
        Tween t = target.CreateTween();
        if (startDelay > 0f)
        {
            t.TweenInterval(startDelay);
        }

        for (int i = 0; i < steps; i++)
        {
            float decay = 1f - ((float)i / steps);
            float ox = ((i % 2 == 0) ? 1f : -1f) * amplitude * decay;
            float oy = ((i % 3 == 0) ? 1f : -1f) * amplitude * 0.7f * decay;
            t.TweenProperty(target, "position", new Vector2(ox, oy), stepSec);
        }

        t.TweenProperty(target, "position", Vector2.Zero, 0.04f);
        TrackTween(t, ownedTweens);
    }

    /// <summary>播放庄家确定、换庄飞行或连庄提示动效；坐标均位于 <c>_skillLayer</c> 局部坐标系。</summary>
    /// <param name="mode">动效模式。</param>
    /// <param name="fromPos">换庄起点坐标；第 1 局或连庄时可为空。</param>
    /// <param name="targetPos">目标庄家角标中心坐标。</param>
    /// <param name="badgeSize">庄标基础尺寸。</param>
    /// <param name="dealerStreak">当前连庄计数（1 表示新庄或首局无加番连庄，&gt;1 显示连庄 ×(n-1)）。</param>
    /// <param name="onLanded">庄标落地/连庄前置提示结束回调（用于点亮真标并无缝衔接发牌）。</param>
    public void PlayBankerIntro(
        BankerAnimMode mode,
        Vector2? fromPos,
        Vector2 targetPos,
        Vector2 badgeSize,
        byte dealerStreak,
        Action? onLanded = null)
    {
        if (Suppressed || !GodotObject.IsInstanceValid(_skillLayer) || _textures.Get(BankerTexturePath) is not { } bankerTex)
        {
            onLanded?.Invoke();
            return;
        }

        Vector2 layerSize = _skillLayer.Size;
        if (layerSize.X <= 1f || layerSize.Y <= 1f)
        {
            layerSize = new Vector2(1280f, 720f);
        }

        Vector2 center = layerSize * 0.5f;
        Vector2 resolvedSize = badgeSize.X > 1f && badgeSize.Y > 1f ? badgeSize : new Vector2(22f, 22f);

        var fxRoot = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Position = Vector2.Zero,
            Size = layerSize,
        };
        _skillLayer.AddChild(fxRoot);

        var ownedTweens = new List<Tween>(12);
        var addMat = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add };

        if (mode == BankerAnimMode.Retain)
        {
            PlayBankerRetainFx(fxRoot, targetPos, center, dealerStreak, addMat, ownedTweens, onLanded);
            return;
        }

        const float BankerTrailSpan = 0.44f;
        BankerRibbonTrail ribbon = CreateBankerRibbonTrail(fxRoot, addMat);

        CpuParticles2D? motes = _textures.Get(GlowTexturePath) is { } moteGlowTex
            ? CreateBokehMotes(moteGlowTex, addMat)
            : null;
        if (motes is not null)
        {
            motes.Emitting = false;
            fxRoot.AddChild(motes);
        }

        var badgeNode = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Size = resolvedSize,
            PivotOffset = resolvedSize * 0.5f,
        };
        fxRoot.AddChild(badgeNode);

        TextureRect? glow = null;
        if (_textures.Get(GlowTexturePath) is { } glowTex)
        {
            Vector2 glowSize = resolvedSize * 2.1f;
            glow = CreateSizedSprite(glowTex, glowSize);
            glow.Material = addMat;
            glow.Modulate = new Color(1f, 0.86f, 0.38f, mode == BankerAnimMode.FirstRound ? 0.42f : 0.32f);
            glow.Position = (resolvedSize - glowSize) * 0.5f;
            badgeNode.AddChild(glow);
        }

        TextureRect sprite = CreateSizedSprite(bankerTex, resolvedSize);
        badgeNode.AddChild(sprite);

        if (mode == BankerAnimMode.FirstRound)
        {
            Vector2 startPos = new(center.X, -resolvedSize.Y * 3.0f);
            Vector2 halfSize = resolvedSize * 0.5f;
            badgeNode.Position = startPos - halfSize;
            badgeNode.Scale = new Vector2(3.0f, 3.0f);

            Vector2 ctrl = ((center + targetPos) * 0.5f)
                + new Vector2(0f, -Mathf.Clamp(center.DistanceTo(targetPos) * 0.28f, 60f, 130f));

            Tween tween = fxRoot.CreateTween();
            tween.TweenProperty(badgeNode, "position", center - halfSize, 0.28f)
                .SetTrans(Tween.TransitionType.Back)
                .SetEase(Tween.EaseType.Out);
            tween.TweenProperty(badgeNode, "scale", new Vector2(3.15f, 3.15f), 0.12f)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.Out);
            tween.TweenProperty(badgeNode, "scale", new Vector2(3.0f, 3.0f), 0.12f)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.In);
            tween.TweenCallback(Callable.From(() =>
            {
                if (motes is not null && GodotObject.IsInstanceValid(motes))
                {
                    motes.Position = center;
                    motes.Emitting = true;
                }
            }));
            tween.TweenMethod(
                Callable.From<float>(t =>
                {
                    Vector2 pos = QuadraticBezier(center, ctrl, targetPos, t);
                    if (GodotObject.IsInstanceValid(badgeNode))
                    {
                        badgeNode.Position = pos - halfSize;
                    }

                    if (motes is not null && GodotObject.IsInstanceValid(motes))
                    {
                        motes.Position = pos;
                    }

                    float outerWidth = Mathf.Lerp(26f, 13f, t);
                    float coreWidth = Mathf.Lerp(9f, 4.5f, t);
                    UpdateBankerRibbonTrail(ribbon, center, ctrl, targetPos, Math.Max(0f, t - BankerTrailSpan), t, outerWidth, coreWidth, 20);
                }),
                0f,
                1f,
                0.40f)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.InOut);
            tween.Parallel().TweenProperty(badgeNode, "scale", Vector2.One, 0.40f)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.InOut);
            if (glow is not null)
            {
                tween.Parallel().TweenProperty(glow, "modulate:a", 0.15f, 0.40f)
                    .SetTrans(Tween.TransitionType.Sine)
                    .SetEase(Tween.EaseType.Out);
            }

            tween.TweenCallback(Callable.From(() =>
            {
                FinishBankerFlight(fxRoot, badgeNode, ribbon, motes, center, ctrl, targetPos, BankerTrailSpan, 13f, 4.5f, addMat, ownedTweens, onLanded);
            }));
            TrackTween(tween, ownedTweens);
        }
        else
        {
            Vector2 startPos = fromPos ?? center;
            Vector2 halfSize = resolvedSize * 0.5f;
            Vector2 ctrl = ((startPos + targetPos) * 0.5f).Lerp(center, 0.42f) + new Vector2(0f, -45f);
            badgeNode.Position = startPos - halfSize;
            badgeNode.Scale = Vector2.One;
            if (motes is not null)
            {
                motes.Position = startPos;
                motes.Emitting = true;
            }

            Tween moveTween = fxRoot.CreateTween();
            moveTween.TweenMethod(
                Callable.From<float>(t =>
                {
                    Vector2 pos = QuadraticBezier(startPos, ctrl, targetPos, t);
                    if (GodotObject.IsInstanceValid(badgeNode))
                    {
                        badgeNode.Position = pos - halfSize;
                    }

                    if (motes is not null && GodotObject.IsInstanceValid(motes))
                    {
                        motes.Position = pos;
                    }

                    float outerWidth = 14f + (8f * Mathf.Sin(t * Mathf.Pi));
                    float coreWidth = outerWidth * 0.34f;
                    UpdateBankerRibbonTrail(ribbon, startPos, ctrl, targetPos, Math.Max(0f, t - BankerTrailSpan), t, outerWidth, coreWidth, 20);
                }),
                0f,
                1f,
                0.56f)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.InOut);
            moveTween.TweenCallback(Callable.From(() =>
            {
                FinishBankerFlight(fxRoot, badgeNode, ribbon, motes, startPos, ctrl, targetPos, BankerTrailSpan, 14f, 14f * 0.34f, addMat, ownedTweens, onLanded);
            }));
            TrackTween(moveTween, ownedTweens);

            Tween scaleTween = fxRoot.CreateTween();
            scaleTween.TweenProperty(badgeNode, "scale", new Vector2(1.8f, 1.8f), 0.28f)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.Out);
            scaleTween.TweenProperty(badgeNode, "scale", Vector2.One, 0.28f)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.In);
            TrackTween(scaleTween, ownedTweens);
        }
    }

    private void FinishBankerFlight(
        Control fxRoot,
        Control badgeNode,
        BankerRibbonTrail ribbon,
        CpuParticles2D? motes,
        Vector2 startPos,
        Vector2 ctrl,
        Vector2 targetPos,
        float trailSpan,
        float endOuterWidth,
        float endCoreWidth,
        CanvasItemMaterial addMat,
        List<Tween> ownedTweens,
        Action? onLanded)
    {
        if (motes is not null && GodotObject.IsInstanceValid(motes))
        {
            motes.Emitting = false;
        }

        if (GodotObject.IsInstanceValid(badgeNode))
        {
            badgeNode.Visible = false;
        }

        if (GodotObject.IsInstanceValid(fxRoot))
        {
            SpawnBankerLandingBurst(fxRoot, targetPos, addMat, ownedTweens);

            Tween retractTween = fxRoot.CreateTween();
            retractTween.TweenMethod(
                Callable.From<float>(progress =>
                {
                    float tStart = Mathf.Lerp(Math.Max(0f, 1f - trailSpan), 1f, progress);
                    float wFactor = 1f - (0.35f * progress);
                    UpdateBankerRibbonTrail(
                        ribbon,
                        startPos,
                        ctrl,
                        targetPos,
                        tStart,
                        1f,
                        endOuterWidth * wFactor,
                        endCoreWidth * wFactor,
                        14);
                }),
                0f,
                1f,
                0.18f)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
            if (GodotObject.IsInstanceValid(ribbon.Outer))
            {
                retractTween.Parallel().TweenProperty(ribbon.Outer, "modulate:a", 0f, 0.18f)
                    .SetTrans(Tween.TransitionType.Sine)
                    .SetEase(Tween.EaseType.Out);
            }

            if (GodotObject.IsInstanceValid(ribbon.Core))
            {
                retractTween.Parallel().TweenProperty(ribbon.Core, "modulate:a", 0f, 0.18f)
                    .SetTrans(Tween.TransitionType.Sine)
                    .SetEase(Tween.EaseType.Out);
            }

            TrackTween(retractTween, ownedTweens);
        }

        onLanded?.Invoke();
        ScheduleBankerCleanup(fxRoot, 0.50f, ownedTweens);
    }

    private void PlayBankerRetainFx(
        Control fxRoot,
        Vector2 targetPos,
        Vector2 center,
        byte dealerStreak,
        CanvasItemMaterial addMat,
        List<Tween> ownedTweens,
        Action? onLanded)
    {
        SpawnBankerLandingBurst(fxRoot, targetPos, addMat, ownedTweens);

        string text = dealerStreak > 1 ? $"连庄 ×{dealerStreak - 1}" : "连庄";
        var label = new Label
        {
            Text = text,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Modulate = new Color(1f, 1f, 1f, 0f),
        };
        label.AddThemeFontSizeOverride("font_size", 18);
        label.AddThemeColorOverride("font_color", new Color(1f, 0.88f, 0.36f, 1f));
        label.AddThemeColorOverride("font_outline_color", Colors.Black);
        label.AddThemeConstantOverride("outline_size", 4);
        UiFont.Apply(label);
        fxRoot.AddChild(label);

        Vector2 labelSize = label.GetMinimumSize();
        Vector2 dir = center - targetPos;
        dir = dir.LengthSquared() > 0.01f ? dir.Normalized() : Vector2.Down;
        Vector2 startPos = targetPos + (dir * 42f) - (labelSize * 0.5f);
        label.Position = startPos;

        Tween labelTween = fxRoot.CreateTween();
        labelTween.TweenProperty(label, "modulate:a", 1f, 0.12f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.Out);
        labelTween.Parallel().TweenProperty(label, "position:y", startPos.Y - 18f, 0.85f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.Out);
        labelTween.TweenInterval(0.45f);
        labelTween.TweenProperty(label, "modulate:a", 0f, 0.28f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(labelTween, ownedTweens);

        Tween callbackTween = fxRoot.CreateTween();
        callbackTween.TweenInterval(0.32f);
        callbackTween.TweenCallback(Callable.From(() => onLanded?.Invoke()));
        TrackTween(callbackTween, ownedTweens);

        ScheduleBankerCleanup(fxRoot, 1.0f, ownedTweens);
    }

    private void SpawnBankerLandingBurst(
        Control fxRoot,
        Vector2 targetPos,
        CanvasItemMaterial addMat,
        List<Tween> ownedTweens)
    {
        if (!Suppressed)
        {
            AudioManager.Instance?.PlaySfx(SfxKind.CardDown);
        }

        if (_textures.Get(RingTexturePath) is { } ringTex)
        {
            Vector2 ringSize = new(46f, 46f);
            TextureRect ring = CreateSizedSprite(ringTex, ringSize);
            ring.Material = addMat;
            ring.PivotOffset = ringSize * 0.5f;
            ring.Position = targetPos - (ringSize * 0.5f);
            ring.Scale = new Vector2(0.50f, 0.50f);
            ring.Modulate = new Color(1f, 0.86f, 0.38f, 0.72f);
            fxRoot.AddChild(ring);

            Tween ringTween = fxRoot.CreateTween();
            ringTween.TweenProperty(ring, "scale", new Vector2(1.38f, 1.38f), 0.28f)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
            ringTween.Parallel().TweenProperty(ring, "modulate:a", 0f, 0.28f)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.Out);
            TrackTween(ringTween, ownedTweens);
        }

        if (_textures.Get(GlowTexturePath) is { } glowTex)
        {
            Vector2 glowSize = new(52f, 52f);
            TextureRect glow = CreateSizedSprite(glowTex, glowSize);
            glow.Material = addMat;
            glow.PivotOffset = glowSize * 0.5f;
            glow.Position = targetPos - (glowSize * 0.5f);
            glow.Scale = new Vector2(0.65f, 0.65f);
            glow.Modulate = new Color(1f, 0.92f, 0.55f, 0.50f);
            fxRoot.AddChild(glow);

            Tween glowTween = fxRoot.CreateTween();
            glowTween.TweenProperty(glow, "scale", new Vector2(1.15f, 1.15f), 0.20f)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.Out);
            glowTween.Parallel().TweenProperty(glow, "modulate:a", 0f, 0.20f)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.Out);
            TrackTween(glowTween, ownedTweens);
        }
    }

    private void ScheduleBankerCleanup(Control fxRoot, float delaySeconds, List<Tween> ownedTweens)
    {
        if (!GodotObject.IsInstanceValid(fxRoot))
        {
            return;
        }

        Tween cleanupTween = fxRoot.CreateTween();
        cleanupTween.TweenInterval(delaySeconds);
        cleanupTween.TweenCallback(Callable.From(() =>
        {
            for (int index = 0; index < ownedTweens.Count; index++)
            {
                _activeTweens.Remove(ownedTweens[index]);
            }

            ownedTweens.Clear();
            if (GodotObject.IsInstanceValid(fxRoot))
            {
                fxRoot.QueueFree();
            }
        }));
        TrackTween(cleanupTween, ownedTweens);
    }

    private readonly record struct BankerRibbonTrail(Line2D Outer, Line2D Core);

    private static BankerRibbonTrail CreateBankerRibbonTrail(Control fxRoot, CanvasItemMaterial addMat)
    {
        var widthCurve = new Curve();
        widthCurve.AddPoint(new Vector2(0f, 0f));
        widthCurve.AddPoint(new Vector2(0.35f, 0.28f));
        widthCurve.AddPoint(new Vector2(0.80f, 0.85f));
        widthCurve.AddPoint(new Vector2(1f, 1f));

        var outerGradient = new Gradient();
        outerGradient.SetColor(0, new Color(1f, 0.72f, 0.18f, 0f));
        outerGradient.AddPoint(0.45f, new Color(1f, 0.80f, 0.28f, 0.32f));
        outerGradient.AddPoint(0.90f, new Color(1f, 0.90f, 0.48f, 0.78f));
        outerGradient.SetColor(outerGradient.GetPointCount() - 1, new Color(1f, 0.96f, 0.72f, 0.88f));

        var coreGradient = new Gradient();
        coreGradient.SetColor(0, new Color(1f, 0.90f, 0.50f, 0f));
        coreGradient.AddPoint(0.55f, new Color(1f, 0.94f, 0.65f, 0.50f));
        coreGradient.SetColor(coreGradient.GetPointCount() - 1, new Color(1f, 0.99f, 0.90f, 0.95f));

        var outer = new Line2D
        {
            Material = addMat,
            JointMode = Line2D.LineJointMode.Round,
            BeginCapMode = Line2D.LineCapMode.Round,
            EndCapMode = Line2D.LineCapMode.Round,
            Antialiased = true,
            WidthCurve = widthCurve,
            Gradient = outerGradient,
        };
        var core = new Line2D
        {
            Material = addMat,
            JointMode = Line2D.LineJointMode.Round,
            BeginCapMode = Line2D.LineCapMode.Round,
            EndCapMode = Line2D.LineCapMode.Round,
            Antialiased = true,
            WidthCurve = widthCurve,
            Gradient = coreGradient,
        };

        fxRoot.AddChild(outer);
        fxRoot.AddChild(core);
        return new BankerRibbonTrail(outer, core);
    }

    private static void UpdateBankerRibbonTrail(
        BankerRibbonTrail ribbon,
        Vector2 p0,
        Vector2 p1,
        Vector2 p2,
        float tStart,
        float tEnd,
        float outerWidth,
        float coreWidth,
        int segments)
    {
        Vector2[] pts = SampleBezierSegment(p0, p1, p2, tStart, tEnd, segments);
        if (GodotObject.IsInstanceValid(ribbon.Outer))
        {
            ribbon.Outer.Width = outerWidth;
            ribbon.Outer.Points = pts;
        }

        if (GodotObject.IsInstanceValid(ribbon.Core))
        {
            ribbon.Core.Width = coreWidth;
            ribbon.Core.Points = pts;
        }
    }

    private static Vector2[] SampleBezierSegment(Vector2 p0, Vector2 p1, Vector2 p2, float tStart, float tEnd, int segments)
    {
        if (tEnd - tStart < 0.001f || segments <= 0)
        {
            return [];
        }

        var pts = new Vector2[segments + 1];
        for (int i = 0; i <= segments; i++)
        {
            float t = Mathf.Lerp(tStart, tEnd, (float)i / segments);
            pts[i] = QuadraticBezier(p0, p1, p2, t);
        }

        return pts;
    }

    private static CpuParticles2D CreateBokehMotes(Texture2D glowTex, CanvasItemMaterial addMat)
    {
        var ramp = new Gradient();
        ramp.SetColor(0, new Color(1f, 0.96f, 0.78f, 0f));
        ramp.AddPoint(0.25f, new Color(1f, 0.88f, 0.45f, 0.75f));
        ramp.SetColor(ramp.GetPointCount() - 1, new Color(1f, 0.74f, 0.24f, 0f));

        return new CpuParticles2D
        {
            Texture = glowTex,
            Material = addMat,
            LocalCoords = false,
            Amount = 22,
            Lifetime = 0.30f,
            EmissionShape = CpuParticles2D.EmissionShapeEnum.Sphere,
            EmissionSphereRadius = 5f,
            Spread = 180f,
            Gravity = new Vector2(0f, -12f),
            InitialVelocityMin = 6f,
            InitialVelocityMax = 22f,
            ScaleAmountMin = 0.014f,
            ScaleAmountMax = 0.032f,
            ColorRamp = ramp,
            Emitting = false,
        };
    }

    private static Vector2 QuadraticBezier(Vector2 p0, Vector2 p1, Vector2 p2, float t)
    {
        float u = 1f - t;
        return (u * u * p0) + (2f * u * t * p1) + (t * t * p2);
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
        _fxQueue.Clear();
        _isPlayingQueuedFx = false;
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

    private void TrackTween(Tween tween, List<Tween> ownedTweens)
    {
        _activeTweens.Add(tween);
        ownedTweens.Add(tween);
    }

    private static TextureRect CreateSizedSprite(Texture2D texture, Vector2 size)
    {
        var rect = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        rect.Texture = texture;
        rect.Size = size;
        return rect;
    }

    private static TextureRect CreateSkillSprite(Texture2D texture, Vector2 size) => CreateSizedSprite(texture, size);
}
