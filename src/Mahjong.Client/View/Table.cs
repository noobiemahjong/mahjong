using System;
using System.Collections.Generic;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Input;
using Mahjong.Client.Settings;
using Mahjong.Client.UI;
using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Settings;

namespace Mahjong.Client.View;

/// <summary>
/// 成品牌桌视图：把 <see cref="TableViewState"/> 落到四朝向贴图节点树，并向 <see cref="ClickRouter"/> 登记可点击控件。
/// 只做展示与交互登记，不引用会话、命令或输入路由；牌面点击只回调 (HandTileView, CommandVerb)。
/// </summary>
public partial class Table : Control
{
    private const int SeatCount = 4;
    private const int DefaultBaseBottom = 6;
    private const int DrawGapPixels = 20;
    private const int SelfDrawGapPixels = 36;
    private const int HorzDiscardTilesPerRow = 12;
    private const int SideDiscardTilesPerColumn = 10;
    private const int HorzHandSeparation = -1;
    private const int SideFlatSeparation = -18;
    private const int SideHandFlatSeparation = -16;
    private const int SideBackSeparation = -60;
    private const float SelfHandMaxWidth = 1150f;
    private const float TopHandMaxWidth = 726f;
    private const float RightSideHandMaxHeight = 532f;
    private const float LeftSideHandMaxHeight = 490f;
    private static readonly Vector2 PlayfieldDesignSize = new(1256f, 708f);

    private static readonly Vector2 SelfHandTileSize = new(74, 114);
    private static readonly Vector2 SelfRevealedTileSize = new(72, 110);
    private static readonly Vector2 SelfSpectatorTileSize = new(46, 70);
    private static readonly Vector2 SelfSpectatorMeldTileSize = new(38, 58);
    private static readonly Vector2 TopHandTileSize = new(44, 66);
    private static readonly Vector2 SideBackTileSize = new(36, 86);
    private static readonly Vector2 SideHandFlatTileSize = new(54, 46);
    private static readonly Vector2 SideFlatTileSize = new(62, 54);
    private static readonly Vector2 HorzFlatTileSize = new(44, 66);
    private static readonly Vector2 SelfMeldTileSize = new(54, 84);
    private static readonly Vector2 TopMeldTileSize = new(36, 54);
    private static readonly Vector2 SideMeldTileSize = new(48, 42);
    private static readonly Vector2 HorseTileSize = new(34, 52);

    private const float AvatarCardWidth = 96f;
    private const float AvatarCardTotalHeight = 112f;
    private const float AvatarPortraitHeight = 100f;
    private const int AvatarCardCornerRadius = 12;
    private const float FlowBorderSpeed = 0.55f;
    private const float FlowBorderWidth = 3.2f;
    private const float FlowBorderTailLength = 0.38f;

    private static readonly Color ActiveNameColor = new(1f, 0.94f, 0.62f, 1f);
    private static readonly Color NormalNameColor = new(0.96f, 0.97f, 0.94f, 1f);
    private static readonly Color NormalBorderGold = new(0.86f, 0.76f, 0.45f, 0.90f);
    private static readonly Color ScorePositiveColor = new(1.0f, 0.90f, 0.48f, 1.0f);
    private static readonly Color ScoreNegativeColor = new(1.0f, 0.52f, 0.48f, 1.0f);
    private static readonly Color ScoreOutlineColor = new(0.06f, 0.08f, 0.05f, 0.95f);
    private static readonly Color FlowBorderBaseColor = new(0x1B / 255f, 0x57 / 255f, 0x40 / 255f, 0.88f);
    private static readonly Color FlowBorderHighlightColor = new(0x5C / 255f, 0xFF / 255f, 0xD2 / 255f, 1.0f);
    private static readonly Color ActiveScorePillBorder = new(0x5C / 255f, 0xFF / 255f, 0xD2 / 255f, 0.78f);
    private static readonly Color HorseHighlightColor = new(1f, 0.85f, 0.25f, 0.88f);
    private static readonly Color MatchHighlightColor = new(0.25f, 0.58f, 1.0f, 0.42f);
    private const float SelectedLiftY = -24f;
    private const float SelectedLiftSeconds = 0.10f;
    private const float DirLightMinAlpha = 0.32f;
    private const float DirLightHalfPeriodSeconds = 0.50f;
    private const float DiscardSignBouncePixels = 6f;
    private const float DiscardSignHalfPeriodSeconds = 0.40f;
    private const float DiscardFlyDurationSeconds = 0.15f;
    private const float DiscardFlyStartScale = 1.12f;

    /// <summary>用合法的哨兵牌种生成牌背路径（牌背姿态下忽略牌种但仍校验合法性）。</summary>
    private static readonly TileType BackPlaceholderType = new(0, SuitType.Character, 1);

    private readonly TileTextureCatalog _textures = new();
    private readonly PlayerWidgets[] _players = new PlayerWidgets[SeatCount];
    private readonly TextureRect[] _dirLights = new TextureRect[SeatCount];
    private readonly List<(Control Control, HandTileView View)> _handWidgets = [];
    private readonly Dictionary<CommandVerb, BaseButton> _actionButtons = [];

    private SafeAreaContainer _safeArea = null!;
    private Control _boardRoot = null!;
    private Control _playfield = null!;
    private HBoxContainer _selfHandAndMelds = null!;
    private HBoxContainer _topHandRow = null!;
    private VBoxContainer _rightHandColumn = null!;
    private VBoxContainer _leftHandColumn = null!;
    private Control _spectatorBanner = null!;
    private Label _spectatorLabel = null!;
    private TextureButton _settingsButton = null!;
    private TextureButton _menuButton = null!;
    private Label _timerLabel = null!;
    private Label _roundNum = null!;
    private Label _wallNum = null!;
    private HBoxContainer _horseZone = null!;
    private Control _actionsRoot = null!;
    private Control _compassRotor = null!;
    private PanelContainer? _jokerBadge;
    private HBoxContainer? _jokerBadgeRow;
    private TileView? _lastJokerBadgeTile;
    private TileView? _lastJokerBadgeIndicator;

    private Texture2D? _bankerTex;
    private Texture2D? _offlineTex;
    private Texture2D? _jokerMarkTex;
    private Texture2D? _discardMarkTex;
    private Texture2D? _winningMarkTex;
    private Texture2D? _highlightTex;
    private Texture2D? _winButtonDefaultTexture;
    private Texture2D? _robKongButtonTexture;
    private GradientTexture2D? _avatarNameScrimTex;
    private Shader? _flowingBorderShader;
    private StyleBoxFlat _normalScorePillStyle = null!;
    private StyleBoxFlat _activeScorePillStyle = null!;

    private TableViewState? _lastState;
    private bool _forceActionsHidden;
    private TableAnimationQueue _animations = null!;
    private Control _skillFxLayer = null!;
    private Tween? _discardFlyTween;
    private Control? _discardFlyGhost;
    private Control? _discardFlyTarget;
    private ushort _discardFlyTileId;
    private int _discardFlyGeneration;
    private HorseRevealPanel _horseRevealPanel = null!;
    private int _activeDirIndex = -1;
    private Tween? _dirLightTween;
    private ushort? _lastSelectedTileId;
    private readonly int[] _dealVisibleCounts = new int[SeatCount];
    private bool _dealActive;
    private bool _dealShowBankerDraw;
    private bool _dealDirty;
    private Tween? _dealTween;
    private byte? _lastBankerRelativeSeat;
    private bool _bankerIntroActive;
    private int _hiddenBankerRelativeSeat = -1;
    private int _bankerIntroGeneration;
    private Tween? _bankerBounceTween;
    private const float ActionsFlyInOffsetX = 140f;
    private const float ActionsFlyInSeconds = 0.22f;
    private float _actionsRestOffsetLeft;
    private float _actionsRestOffsetRight;
    private bool _actionsWereVisible;
    private Tween? _actionsTween;
    private Tween? _winPulseTween;

    private const int TenpaiColumns = 7;
    private const float TenpaiFadeSeconds = 0.3f;
    private static readonly Vector2 TenpaiCellSize = new(44, 68);
    private static readonly Vector2 TenpaiSignSize = new(30, 40);
    private static readonly Color TenpaiGreyModulate = new(0.52f, 0.52f, 0.52f, 1f);
    private static readonly Color TenpaiPanelFill = new(0.973f, 0.988f, 0.980f, 0.97f);
    private static readonly Color TenpaiPanelBorder = new(0.400f, 0.890f, 0.933f, 0.95f);
    private static readonly Color TenpaiTitleColor = new(0.067f, 0.420f, 0.294f, 1f);
    private static readonly Color TenpaiSummaryColor = new(0.150f, 0.320f, 0.250f, 1f);

    private PanelContainer _tenpaiPanel = null!;
    private VBoxContainer _tenpaiBody = null!;
    private TextureButton _tipsButton = null!;
    private Font? _numFont;
    private Tween? _tipsTween;
    private TenpaiHint? _tenpaiState;
    private bool _tipsOpen;
    private bool _tipsShown;
    private bool _tipsInteractive;

    /// <summary>顶部菜单（返回）按钮点击事件。</summary>
    public event Action? MenuPressed;

    /// <summary>顶部设置按钮点击事件。</summary>
    public event Action? SettingsPressed;

    private sealed class PlayerWidgets
    {
        public required TextureRect Avatar { get; init; }

        public required Panel NormalBorder { get; init; }

        public required ColorRect ActiveFlowBorder { get; init; }

        public required Panel ScorePill { get; init; }

        public required Label Name { get; init; }

        public required Label Score { get; init; }

        public required TextureRect BankerMark { get; init; }

        public required BotBadgeIcon BotMark { get; init; }

        public required Control OfflineMark { get; init; }

        public required TextureRect OfflineIcon { get; init; }

        public required Label StateBadge { get; init; }

        public required PanelContainer RoundContinueBadgePanel { get; init; }

        public required Label RoundContinueBadgeLabel { get; init; }

        public required BoxContainer Hand { get; init; }

        public required BoxContainer Melds { get; init; }

        public required Control Discards { get; init; }

        public required BoxContainer Revealed { get; init; }
    }

    public override void _Process(double delta)
    {
        if (!_textures.IsPrewarmed)
        {
            _textures.PrewarmStep(3);
        }
    }

    public override void _Ready()
    {
        _textures.SetSkin(ClientSettings.Current.TileSkin);
        ClientSettings.Changed += OnClientSettingsChanged;
        LoadSharedTextures();

        _safeArea = GetNode<SafeAreaContainer>("%SafeArea");
        _boardRoot = GetNode<Control>("SafeArea/BoardRoot");
        _playfield = GetNode<Control>("%Playfield");
        _selfHandAndMelds = GetNode<HBoxContainer>("SafeArea/BoardRoot/Playfield/Players/Player0/HandAndMelds");
        _topHandRow = GetNode<HBoxContainer>("SafeArea/BoardRoot/Playfield/Players/Player2/TopRow");
        _rightHandColumn = GetNode<VBoxContainer>("SafeArea/BoardRoot/Playfield/Players/Player1/HandColumn");
        _leftHandColumn = GetNode<VBoxContainer>("SafeArea/BoardRoot/Playfield/Players/Player3/HandColumn");
        _boardRoot.Resized += UpdatePlayfieldLayout;
        _spectatorBanner = GetNode<Control>("%SpectatorBanner");
        _spectatorLabel = GetNode<Label>("%SpectatorLabel");
        _settingsButton = GetNode<TextureButton>("%SettingsButton");
        _menuButton = GetNode<TextureButton>("%MenuButton");
        _timerLabel = GetNode<Label>("%TimerLabel");
        _roundNum = GetNode<Label>("%RoundNum");
        _wallNum = GetNode<Label>("%WallNum");
        _horseZone = GetNode<HBoxContainer>("%HorseZone");
        _actionsRoot = GetNode<Control>("%Actions");
        _compassRotor = GetNode<Control>("%CompassRotor");
        _actionsRestOffsetLeft = _actionsRoot.OffsetLeft;
        _actionsRestOffsetRight = _actionsRoot.OffsetRight;

        for (int dir = 0; dir < SeatCount; dir++)
        {
            _dirLights[dir] = GetNode<TextureRect>($"%Dir{dir}");
            _dirLights[dir].Visible = false;
        }

        _settingsButton.Pressed += OnSettingsButtonPressed;
        _menuButton.Pressed += OnMenuButtonPressed;

        _players[0] = BuildPlayerWidgets(
            "SafeArea/BoardRoot/Playfield/Players/Player0",
            "InfoSlot",
            "HandAndMelds/Hand",
            "HandAndMelds/Melds",
            "Discards",
            "Revealed");
        _players[0].Discards.GetParent().MoveChild(_players[0].Discards, -1);
        _players[1] = BuildPlayerWidgets(
            "SafeArea/BoardRoot/Playfield/Players/Player1",
            "InfoSlot",
            "HandColumn/Hand",
            "HandColumn/Melds",
            "Discards",
            "Revealed");
        _players[2] = BuildPlayerWidgets(
            "SafeArea/BoardRoot/Playfield/Players/Player2",
            "InfoSlot",
            "TopRow/Hand",
            "TopRow/Melds",
            "Discards",
            "TopRow/Revealed");
        _players[3] = BuildPlayerWidgets(
            "SafeArea/BoardRoot/Playfield/Players/Player3",
            "InfoSlot",
            "HandColumn/Hand",
            "HandColumn/Melds",
            "Discards",
            "Revealed");

        _actionButtons[CommandVerb.Pong] = _actionsRoot.GetNode<BaseButton>("Pong");
        _actionButtons[CommandVerb.Kong] = _actionsRoot.GetNode<BaseButton>("Kong");
        _actionButtons[CommandVerb.Win] = _actionsRoot.GetNode<BaseButton>("Win");
        _actionButtons[CommandVerb.Pass] = _actionsRoot.GetNode<BaseButton>("Pass");
        _winButtonDefaultTexture = (_actionButtons[CommandVerb.Win] as TextureButton)?.TextureNormal;
        foreach (BaseButton button in _actionButtons.Values)
        {
            button.MouseFilter = MouseFilterEnum.Ignore;
            button.Visible = false;
        }

        BuildTenpaiNodes();
        BuildJokerBadge();
        BuildFxLayer();
        UpdatePlayfieldLayout();
    }

    /// <summary>退出场景树时彻底清理所有在途动画与特效节点。</summary>
    public override void _ExitTree()
    {
        ClientSettings.Changed -= OnClientSettingsChanged;
        if (_boardRoot is not null && GodotObject.IsInstanceValid(_boardRoot))
        {
            _boardRoot.Resized -= UpdatePlayfieldLayout;
        }

        StopDirLightTween();
        StopDealSequence();
        StopActionsTween();
        StopDiscardFly();
        _animations?.KillAllTweens();
        _horseRevealPanel?.Cancel();
    }

    private void OnClientSettingsChanged(ClientSettingsData settings)
    {
        if (string.Equals(_textures.Skin, settings.TileSkin, StringComparison.Ordinal))
        {
            return;
        }

        _textures.SetSkin(settings.TileSkin);
        _dealDirty = true;
        if (_lastState is not null && GodotObject.IsInstanceValid(this))
        {
            _dealDirty = false;
            Apply(_lastState);
        }
    }

    /// <summary>按可用区域等比缩放核心牌桌；高屏（如 3:2 平板）垂直偏下便于拇指操作，超宽屏水平居中避免拉散。</summary>
    private void UpdatePlayfieldLayout()
    {
        if (_boardRoot is null || _playfield is null || !GodotObject.IsInstanceValid(_boardRoot) || !GodotObject.IsInstanceValid(_playfield))
        {
            return;
        }

        Vector2 avail = _boardRoot.Size;
        if (avail.X <= 1f || avail.Y <= 1f)
        {
            avail = PlayfieldDesignSize;
        }

        float scale = MathF.Min(avail.X / PlayfieldDesignSize.X, avail.Y / PlayfieldDesignSize.Y);
        _playfield.Size = PlayfieldDesignSize;
        _playfield.Scale = new Vector2(scale, scale);

        Vector2 scaled = PlayfieldDesignSize * scale;
        float posX = MathF.Round((avail.X - scaled.X) * 0.5f);
        float posY = avail.Y > scaled.Y
            ? MathF.Round((avail.Y - scaled.Y) * 0.70f)
            : MathF.Round((avail.Y - scaled.Y) * 0.5f);
        _playfield.Position = new Vector2(posX, posY);
    }

    /// <summary>当自己手牌与副露总宽超出牌桌宽度时贴左下角锚点等比微缩，防止裁边。</summary>
    private void FitSelfHandRow()
    {
        if (_selfHandAndMelds is null || !GodotObject.IsInstanceValid(_selfHandAndMelds))
        {
            return;
        }

        float neededWidth = _selfHandAndMelds.GetCombinedMinimumSize().X;
        Vector2 boxSize = _selfHandAndMelds.Size;
        _selfHandAndMelds.PivotOffset = new Vector2(0f, boxSize.Y);
        if (neededWidth > SelfHandMaxWidth && neededWidth > 1f)
        {
            float factor = SelfHandMaxWidth / neededWidth;
            _selfHandAndMelds.Scale = new Vector2(factor, factor);
        }
        else
        {
            _selfHandAndMelds.Scale = Vector2.One;
        }
    }

    /// <summary>当对家手牌与副露总宽超出容器设计宽度时以左上角为轴心等比微缩，使右缘锁死在锚点且不压头像。</summary>
    private void FitTopHandRow()
    {
        if (_topHandRow is null || !GodotObject.IsInstanceValid(_topHandRow))
        {
            return;
        }

        float neededWidth = _topHandRow.GetCombinedMinimumSize().X;
        _topHandRow.PivotOffset = Vector2.Zero;
        if (neededWidth > TopHandMaxWidth && neededWidth > 1f)
        {
            float factor = TopHandMaxWidth / neededWidth;
            _topHandRow.Scale = new Vector2(factor, factor);
        }
        else
        {
            _topHandRow.Scale = Vector2.One;
        }
    }

    /// <summary>当左右家手牌与副露总高超出设计高度时以顶部居中为轴心等比微缩，严格锁住底缘不探入底牌区。</summary>
    private static void FitSideHandColumn(Control handColumn, float maxHeight)
    {
        if (handColumn is null || !GodotObject.IsInstanceValid(handColumn))
        {
            return;
        }

        float neededHeight = handColumn.GetCombinedMinimumSize().Y;
        handColumn.PivotOffset = new Vector2(handColumn.Size.X * 0.5f, 0f);
        if (neededHeight > maxHeight && neededHeight > 1f)
        {
            float factor = maxHeight / neededHeight;
            handColumn.Scale = new Vector2(factor, factor);
        }
        else
        {
            handColumn.Scale = Vector2.One;
        }
    }

    /// <summary>创建技能特效层并初始化 <see cref="TableAnimationQueue"/> 与 <see cref="HorseRevealPanel"/>。</summary>
    private void BuildFxLayer()
    {
        _skillFxLayer = new Control
        {
            Name = "SkillFxLayer",
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = 10,
        };
        _playfield.AddChild(_skillFxLayer);
        _skillFxLayer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _animations = new TableAnimationQueue(_skillFxLayer, _textures);

        _horseRevealPanel = new HorseRevealPanel { Name = "HorseRevealPanel" };
        AddChild(_horseRevealPanel);
        _horseRevealPanel.Initialize(_textures);
    }

    /// <summary>当前是否正在播放开局 4 张一批的分段发牌动画。</summary>
    public bool IsDealing => _dealActive;

    /// <summary>设置是否抑制表现层动画与语音（回放倍速 &gt; 1.0x 或追帧时置 true）。</summary>
    public void SetAnimationsSuppressed(bool suppressed)
    {
        if (_animations is null)
        {
            return;
        }

        _animations.Suppressed = suppressed;
        if (suppressed)
        {
            StopBankerIntro();
            StopDealSequence();
            StopDiscardFly();
            _animations.FlushImmediate();
        }
    }

    /// <summary>播放选牌音效。</summary>
    public void PlaySelectSfx() => _animations?.PlaySelectSfx();

    /// <summary>播放发牌音效。</summary>
    public void PlayDealSfx() => _animations?.PlayDealSfx();

    /// <summary>播放开局音效。</summary>
    public void PlayOpeningSfx() => _animations?.PlayOpeningSfx();

    /// <summary>播放局末摊牌/揭示手牌音效，支持延迟以错开胡牌语音。</summary>
    public void PlayRevealHandSfx(float delaySeconds = 0f) => _animations?.PlayRevealHandSfx(delaySeconds);

    /// <summary>播放弃牌音效并在 0.15s 后播报牌名语音。</summary>
    public void PlayDiscardAudio(TileType type, string? voiceGender = null) => _animations?.PlayDiscardAudio(type, voiceGender);

    /// <summary>在对应相对座位上方播放碰/杠/自摸特效并联动语音。</summary>
    public void PlaySkillFx(byte relativeSeat, SkillFxKind kind, string? voiceGender = null) => _animations?.PlaySkillFx(relativeSeat, kind, voiceGender);

    /// <summary>在牌桌中央播放跟庄/十二张落地等局势提醒横幅（经 FIFO 动效队列串行播放）。</summary>
    public void PlayTableBanner(TableBannerKind kind, string subtitle) => _animations?.PlayTableBanner(kind, subtitle);

    /// <summary>启动从庄家开始的 4-4-4-1 分段发牌动画（末段补齐庄家第 14 张摸牌）。</summary>
    public void StartDealSequence(byte bankerRelativeSeat, Action? onCompleted = null)
    {
        StopDealSequence();
        if (_animations is { Suppressed: true })
        {
            onCompleted?.Invoke();
            return;
        }

        int startSeat = bankerRelativeSeat % SeatCount;
        Array.Clear(_dealVisibleCounts);
        _dealShowBankerDraw = false;
        _dealActive = true;
        _dealDirty = true;

        Tween tween = CreateTween();
        for (int round = 0; round < 3; round++)
        {
            for (int offset = 0; offset < SeatCount; offset++)
            {
                int rel = (startSeat + offset) % SeatCount;
                tween.TweenCallback(Callable.From(() =>
                {
                    _dealVisibleCounts[rel] += 4;
                    _dealDirty = true;
                    _animations?.PlayDealSfx();
                }));
                tween.TweenInterval(0.14f);
            }
        }

        for (int offset = 0; offset < SeatCount; offset++)
        {
            int rel = (startSeat + offset) % SeatCount;
            tween.TweenCallback(Callable.From(() =>
            {
                _dealVisibleCounts[rel] += 1;
                _dealDirty = true;
                _animations?.PlayDealSfx();
            }));
            tween.TweenInterval(0.10f);
        }

        tween.TweenCallback(Callable.From(() =>
        {
            _dealShowBankerDraw = true;
            _dealDirty = true;
        }));
        tween.TweenInterval(0.18f);

        tween.TweenCallback(Callable.From(() =>
        {
            _dealActive = false;
            _dealShowBankerDraw = false;
            _dealTween = null;
            _dealDirty = true;
            onCompleted?.Invoke();
        }));

        _dealTween = tween;
    }

    private void StopDealSequence()
    {
        if (_dealTween is not null && GodotObject.IsInstanceValid(_dealTween))
        {
            _dealTween.Kill();
        }

        _dealTween = null;
        if (_dealActive || _dealShowBankerDraw)
        {
            _dealActive = false;
            _dealShowBankerDraw = false;
            _dealDirty = true;
        }

        Array.Clear(_dealVisibleCounts);
    }

    /// <summary>播放庄家确定（首局）、换庄飞行或连庄提示动效。</summary>
    public void PlayBankerIntro(byte roundNo, byte bankerRelativeSeat, byte dealerStreak, Action? onLanded = null)
    {
        StopBankerIntro();
        byte target = (byte)(bankerRelativeSeat % SeatCount);
        byte? prev = roundNo == 1 ? null : _lastBankerRelativeSeat;
        _lastBankerRelativeSeat = target;

        if (_animations is { Suppressed: true })
        {
            onLanded?.Invoke();
            return;
        }

        BankerAnimMode mode = prev is null
            ? BankerAnimMode.FirstRound
            : prev.Value != target
                ? BankerAnimMode.Transfer
                : BankerAnimMode.Retain;

        if (mode != BankerAnimMode.Retain)
        {
            _hiddenBankerRelativeSeat = target;
            _players[target].BankerMark.Visible = false;
        }

        _bankerIntroActive = true;
        int gen = ++_bankerIntroGeneration;

        bool needsDeferredLayout = !GodotObject.IsInstanceValid(_skillFxLayer)
            || _skillFxLayer.Size.X <= 1f
            || _players[target].BankerMark.GetGlobalRect().Size.X <= 1f;
        if (needsDeferredLayout)
        {
            Callable.From(() => LaunchBankerIntro(gen, mode, prev, target, dealerStreak, onLanded)).CallDeferred();
        }
        else
        {
            LaunchBankerIntro(gen, mode, prev, target, dealerStreak, onLanded);
        }
    }

    /// <summary>先播放庄家定庄/换庄/连庄动效，落地瞬间无缝衔接 4-4-4-1 发牌动画。</summary>
    public void StartRoundIntroAndDeal(byte roundNo, byte bankerRelativeSeat, byte dealerStreak, Action? onCompleted = null)
    {
        StopDealSequence();
        if (_animations is { Suppressed: true })
        {
            StartDealSequence(bankerRelativeSeat, onCompleted);
            return;
        }

        Array.Clear(_dealVisibleCounts);
        _dealShowBankerDraw = false;
        _dealActive = true;
        _dealDirty = true;

        PlayBankerIntro(roundNo, bankerRelativeSeat, dealerStreak, onLanded: () =>
        {
            StartDealSequence(bankerRelativeSeat, onCompleted);
        });
    }

    private void LaunchBankerIntro(
        int gen,
        BankerAnimMode mode,
        byte? prev,
        byte target,
        byte dealerStreak,
        Action? onLanded)
    {
        if (gen != _bankerIntroGeneration)
        {
            return;
        }

        TextureRect targetMark = _players[target].BankerMark;
        Vector2 targetPos = GetBankerMarkCenterInSkillLayer(target);
        Vector2? fromPos = prev.HasValue ? GetBankerMarkCenterInSkillLayer(prev.Value) : null;
        Vector2 badgeSize = targetMark.Size.X > 1f && targetMark.Size.Y > 1f
            ? targetMark.Size
            : new Vector2(22f, 22f);

        if (mode == BankerAnimMode.Retain)
        {
            PlayBankerMarkBounce(target);
        }

        _animations.PlayBankerIntro(
            mode,
            fromPos,
            targetPos,
            badgeSize,
            dealerStreak,
            onLanded: () =>
            {
                if (gen != _bankerIntroGeneration)
                {
                    return;
                }

                _bankerIntroActive = false;
                _hiddenBankerRelativeSeat = -1;
                RevealAndBounceBankerMark(target, bounce: mode != BankerAnimMode.Retain);
                onLanded?.Invoke();
            });
    }

    private Vector2 GetBankerMarkCenterInSkillLayer(byte relativeSeat)
    {
        TextureRect mark = _players[relativeSeat % SeatCount].BankerMark;
        Vector2 globalCenter = mark.GetGlobalRect().GetCenter();
        if (!GodotObject.IsInstanceValid(_skillFxLayer))
        {
            return globalCenter;
        }

        return _skillFxLayer.GetGlobalTransformWithCanvas().AffineInverse() * globalCenter;
    }

    private void RevealAndBounceBankerMark(byte relativeSeat, bool bounce)
    {
        TextureRect mark = _players[relativeSeat % SeatCount].BankerMark;
        if (!GodotObject.IsInstanceValid(mark))
        {
            return;
        }

        mark.Visible = true;
        if (bounce)
        {
            PlayBankerMarkBounce(relativeSeat);
        }
    }

    private void PlayBankerMarkBounce(byte relativeSeat)
    {
        if (_bankerBounceTween is not null && GodotObject.IsInstanceValid(_bankerBounceTween))
        {
            _bankerBounceTween.Kill();
        }

        TextureRect mark = _players[relativeSeat % SeatCount].BankerMark;
        if (!GodotObject.IsInstanceValid(mark))
        {
            return;
        }

        mark.PivotOffset = mark.Size * 0.5f;
        mark.Scale = new Vector2(1.45f, 1.45f);

        Tween tween = mark.CreateTween();
        tween.TweenProperty(mark, "scale", Vector2.One, 0.24f)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        _bankerBounceTween = tween;
    }

    private void StopBankerIntro()
    {
        _bankerIntroGeneration++;
        _bankerIntroActive = false;
        _hiddenBankerRelativeSeat = -1;

        if (_bankerBounceTween is not null && GodotObject.IsInstanceValid(_bankerBounceTween))
        {
            _bankerBounceTween.Kill();
        }

        _bankerBounceTween = null;

        for (int i = 0; i < SeatCount; i++)
        {
            TextureRect? mark = _players[i]?.BankerMark;
            if (mark is null || !GodotObject.IsInstanceValid(mark))
            {
                continue;
            }

            mark.Scale = Vector2.One;
            if (_lastState is not null && i < _lastState.Players.Count)
            {
                mark.Visible = _lastState.Players[i].IsBanker;
            }
        }
    }

    /// <summary>瞬间完成并清空在途动效。</summary>
    public void FlushAnimations()
    {
        StopBankerIntro();
        StopDealSequence();
        StopActionsTween();
        _animations?.FlushImmediate();
        _horseRevealPanel?.FlushImmediate();
    }

    /// <summary>跨局复位：清空全部在途动效、技能特效、翻马面板与方位呼吸灯。</summary>
    public void ResetAnimations()
    {
        _lastSelectedTileId = null;
        StopBankerIntro();
        StopDirLightTween();
        StopDealSequence();
        StopActionsTween();
        StopDiscardFly();
        _animations?.KillAllTweens();
        _horseRevealPanel?.Cancel();
    }

    /// <summary>展示胡牌翻马灼烧揭牌面板；全部动画结束停留 1 秒后自动关闭并调用 <paramref name="onCompleted"/>。</summary>
    public void ShowHorseReveal(IReadOnlyList<TileView> horses, Action onCompleted)
    {
        if (_horseRevealPanel is null)
        {
            onCompleted();
            return;
        }

        _horseRevealPanel.ShowHorses(horses, onCompleted);
    }

    /// <summary>取消并隐藏在途翻马面板。</summary>
    public void CancelHorseReveal() => _horseRevealPanel?.Cancel();

    /// <summary>创建 <c>TenpaiPanel</c> 与 <c>TipsButton</c>：都挂在 Playfield 下，不拦截输入，点击由 ClickRouter 命中。</summary>
    private void BuildTenpaiNodes()
    {
        _numFont = ResourceLoader.Exists("res://content/fonts/num.ttf")
            ? ResourceLoader.Load<Font>("res://content/fonts/num.ttf")
            : null;

        _tenpaiPanel = new PanelContainer
        {
            Name = "TenpaiPanel",
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = 5,
        };
        Texture2D? tenpaiTex = _textures.Get("art/ui_v2/tenpai_card.png");
        StyleBox tenpaiStyle = tenpaiTex is not null
            ? new StyleBoxTexture
            {
                Texture = tenpaiTex,
                TextureMarginLeft = 16,
                TextureMarginRight = 16,
                TextureMarginTop = 16,
                TextureMarginBottom = 16,
                ContentMarginLeft = 18,
                ContentMarginRight = 18,
                ContentMarginTop = 14,
                ContentMarginBottom = 16,
            }
            : new StyleBoxFlat
            {
                BgColor = TenpaiPanelFill,
                BorderColor = TenpaiPanelBorder,
                BorderWidthLeft = 2,
                BorderWidthTop = 2,
                BorderWidthRight = 2,
                BorderWidthBottom = 2,
                CornerRadiusTopLeft = 14,
                CornerRadiusTopRight = 14,
                CornerRadiusBottomLeft = 14,
                CornerRadiusBottomRight = 14,
                ContentMarginLeft = 14,
                ContentMarginRight = 14,
                ContentMarginTop = 8,
                ContentMarginBottom = 10,
                ShadowColor = new Color(0.027f, 0.141f, 0.110f, 0.28f),
                ShadowSize = 12,
                ShadowOffset = new Vector2(0, 4),
            };
        _tenpaiPanel.AddThemeStyleboxOverride("panel", tenpaiStyle);
        _tenpaiBody = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _tenpaiBody.AddThemeConstantOverride("separation", 4);
        _tenpaiPanel.AddChild(_tenpaiBody);
        _playfield.AddChild(_tenpaiPanel);
        _tenpaiPanel.SetAnchorsAndOffsetsPreset(LayoutPreset.CenterBottom);
        _tenpaiPanel.GrowHorizontal = GrowDirection.Both;
        _tenpaiPanel.GrowVertical = GrowDirection.Begin;
        _tenpaiPanel.OffsetLeft = 0f;
        _tenpaiPanel.OffsetRight = 0f;
        _tenpaiPanel.OffsetBottom = -148f;
        _tenpaiPanel.OffsetTop = -148f;

        Texture2D? tipsTexture = _textures.Get("art/ui/ui_btn_tips.png");
        _tipsButton = new TextureButton
        {
            Name = "TipsButton",
            TextureNormal = tipsTexture,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
            IgnoreTextureSize = true,
            StretchMode = TextureButton.StretchModeEnum.KeepAspectCentered,
            ZIndex = 4,
        };
        _playfield.AddChild(_tipsButton);
        _tipsButton.SetAnchorsPreset(LayoutPreset.TopLeft);
        _tipsButton.OffsetLeft = TipsRestX;
        _tipsButton.OffsetRight = TipsRestX + 64f;
        _tipsButton.OffsetTop = 514f;
        _tipsButton.OffsetBottom = 578f;
    }

    private const float TipsRestX = 34f;

    /// <summary>调整牌桌底部安全边距（回放播放器用，避免底栏遮挡 0 号位手牌）。</summary>
    public void SetBottomInset(int pixels)
    {
        if (_safeArea is null)
        {
            return;
        }

        _safeArea.BaseBottom = DefaultBaseBottom + Math.Max(0, pixels);
        _safeArea.ApplySafeArea();
    }

    /// <summary>强制隐藏或恢复操作按钮栏（回放模式用于锁定只读）。</summary>
    public void SetActionsVisible(bool visible)
    {
        _forceActionsHidden = !visible;
        if (_forceActionsHidden && _actionsRoot is not null)
        {
            _actionsRoot.Visible = false;
        }
    }

    /// <summary>
    /// 渲染一帧并重新登记交互：内容不变时只重登记，避免每帧重建节点。
    /// 手牌与启用的动作按钮登记到 <paramref name="router"/>；不可见或禁用控件不登记。
    /// </summary>
    public void Render(
        TableViewState state,
        ClickRouter router,
        Action<HandTileView> onTile,
        Action<CommandVerb> onAction,
        Action<HandTileView>? onTileSwipeUp = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(onTile);
        ArgumentNullException.ThrowIfNull(onAction);

        if (_dealDirty || !SameContent(_lastState, state))
        {
            _dealDirty = false;
            Apply(state);
            _lastState = state;
        }

        _timerLabel.Text = state.CountdownSeconds >= 0 ? state.CountdownSeconds.ToString("D2") : "--";

        foreach ((Control control, HandTileView view) in _handWidgets)
        {
            HandTileView captured = view;
            if (onTileSwipeUp is not null)
            {
                router.Register(control, () => onTile(captured), () => onTileSwipeUp(captured));
            }
            else
            {
                router.Register(control, () => onTile(captured));
            }
        }

        if (_tipsInteractive && _tipsButton.Visible)
        {
            router.Register(_tipsButton, OnTipsPressed);
        }

        if (_actionsRoot.Visible)
        {
            foreach ((CommandVerb verb, BaseButton button) in _actionButtons)
            {
                if (!button.Visible || button.Disabled)
                {
                    continue;
                }

                CommandVerb captured = verb;
                router.Register(button, () => onAction(captured));
            }
        }
    }

    private void LoadSharedTextures()
    {
        _bankerTex = _textures.Get("art/ui/ui_blanker.png");
        _offlineTex = _textures.Get("art/ui/ui_offline_flag.png");
        _highlightTex = _textures.Get("art/ui/ui_highlight.png");
        _jokerMarkTex = _textures.GetMark("joker");
        _discardMarkTex = _textures.GetMark("discard");
        _winningMarkTex = _textures.GetMark("winning");

        var scrimGradient = new Gradient
        {
            Offsets = [0.0f, 0.50f, 1.0f],
            Colors =
            [
                new Color(0.02f, 0.08f, 0.06f, 0.0f),
                new Color(0.03f, 0.10f, 0.07f, 0.65f),
                new Color(0.02f, 0.08f, 0.06f, 0.90f),
            ],
        };
        _avatarNameScrimTex = new GradientTexture2D
        {
            Width = 1,
            Height = 64,
            Fill = GradientTexture2D.FillEnum.Linear,
            FillFrom = new Vector2(0, 0),
            FillTo = new Vector2(0, 1),
            Gradient = scrimGradient,
        };

        _flowingBorderShader = new Shader
        {
            Code = """
                shader_type canvas_item;

                uniform vec2 rect_size = vec2(96.0, 100.0);
                uniform float corner_radius = 12.0;
                uniform float border_width = 3.2;
                uniform float speed = 0.55;
                uniform float tail_length = 0.38;
                uniform vec4 base_color : source_color = vec4(0.1059, 0.3412, 0.2510, 0.88);
                uniform vec4 highlight_color : source_color = vec4(0.3608, 1.0, 0.8235, 1.0);

                float streak(float ph, float len) {
                    float head = 0.96;
                    float start = max(0.0, head - len);
                    return smoothstep(start, head, ph) * (1.0 - smoothstep(head, 1.0, ph));
                }

                void fragment() {
                    vec2 half_size = rect_size * 0.5;
                    vec2 p = (UV - 0.5) * rect_size;
                    float r = max(0.0, corner_radius - 0.75);
                    vec2 q = abs(p) - (half_size - vec2(0.75 + r));
                    float sdf = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;

                    float outer = 1.0 - smoothstep(-0.75, 0.75, sdf);
                    float inner = smoothstep(-border_width - 0.75, -border_width + 0.75, sdf);
                    float ring = outer * inner;

                    float t = (atan(p.y, p.x) + 3.14159265) / 6.2831853;
                    float phase1 = fract(t - TIME * speed);
                    float phase2 = fract(phase1 + 0.5);
                    float flow = clamp(streak(phase1, tail_length) + 0.72 * streak(phase2, tail_length), 0.0, 1.0);

                    vec4 col = mix(base_color, highlight_color, pow(flow, 0.85));
                    COLOR = vec4(col.rgb, col.a * ring);
                }
                """,
        };

        _normalScorePillStyle = BuildScorePillStyle(NormalBorderGold);
        _activeScorePillStyle = BuildScorePillStyle(ActiveScorePillBorder);
    }

    private static StyleBoxFlat BuildScorePillStyle(Color borderColor) => new()
    {
        BgColor = new Color(0.05f, 0.17f, 0.13f, 0.96f),
        BorderColor = borderColor,
        BorderWidthLeft = 1,
        BorderWidthTop = 1,
        BorderWidthRight = 1,
        BorderWidthBottom = 1,
        CornerRadiusTopLeft = 11,
        CornerRadiusTopRight = 11,
        CornerRadiusBottomLeft = 11,
        CornerRadiusBottomRight = 11,
        ShadowColor = new Color(0f, 0f, 0f, 0.45f),
        ShadowSize = 3,
    };

    private PlayerWidgets BuildPlayerWidgets(
        string playerRootPath,
        string infoSlotPath,
        string handPath,
        string meldsPath,
        string discardsPath,
        string revealedPath)
    {
        Control root = GetNode<Control>(playerRootPath);
        Control infoSlot = root.GetNode<Control>(infoSlotPath);

        var outer = new Control
        {
            CustomMinimumSize = new Vector2(AvatarCardWidth, AvatarCardTotalHeight),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        infoSlot.AddChild(outer);
        outer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // 卡片底部柔和暗阴影（无外发光）
        var dropShadow = new Panel
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Position = Vector2.Zero,
            Size = new Vector2(AvatarCardWidth, AvatarPortraitHeight),
        };
        dropShadow.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0f, 0f, 0f, 0.25f),
            CornerRadiusTopLeft = AvatarCardCornerRadius,
            CornerRadiusTopRight = AvatarCardCornerRadius,
            CornerRadiusBottomLeft = AvatarCardCornerRadius,
            CornerRadiusBottomRight = AvatarCardCornerRadius,
            ShadowColor = new Color(0f, 0f, 0f, 0.42f),
            ShadowSize = 4,
            ShadowOffset = new Vector2(0, 2),
        });
        outer.AddChild(dropShadow);

        // 圆角裁剪头像卡（96×100）
        var clipPanel = new Panel
        {
            ClipChildren = CanvasItem.ClipChildrenMode.AndDraw,
            MouseFilter = MouseFilterEnum.Ignore,
            Position = Vector2.Zero,
            Size = new Vector2(AvatarCardWidth, AvatarPortraitHeight),
        };
        clipPanel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.95f, 0.91f, 0.82f, 1.0f),
            CornerRadiusTopLeft = AvatarCardCornerRadius,
            CornerRadiusTopRight = AvatarCardCornerRadius,
            CornerRadiusBottomLeft = AvatarCardCornerRadius,
            CornerRadiusBottomRight = AvatarCardCornerRadius,
        });
        outer.AddChild(clipPanel);

        var avatar = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            MouseFilter = MouseFilterEnum.Ignore,
            Texture = _textures.GetAvatar(1),
        };
        clipPanel.AddChild(avatar);
        avatar.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        avatar.OffsetTop = -4f;
        avatar.OffsetBottom = -4f;

        var scrim = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            MouseFilter = MouseFilterEnum.Ignore,
            Texture = _avatarNameScrimTex,
        };
        clipPanel.AddChild(scrim);
        scrim.AnchorLeft = 0f;
        scrim.AnchorRight = 1f;
        scrim.AnchorTop = 0.62f;
        scrim.AnchorBottom = 1f;

        var nameLabel = new Label
        {
            MouseFilter = MouseFilterEnum.Ignore,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        nameLabel.AddThemeFontSizeOverride("font_size", 13);
        nameLabel.AddThemeColorOverride("font_color", NormalNameColor);
        nameLabel.AddThemeColorOverride("font_outline_color", new Color(0.03f, 0.08f, 0.06f, 0.95f));
        nameLabel.AddThemeConstantOverride("outline_size", 2);
        clipPanel.AddChild(nameLabel);
        nameLabel.AnchorLeft = 0f;
        nameLabel.AnchorRight = 1f;
        nameLabel.AnchorTop = 0.72f;
        nameLabel.AnchorBottom = 0.91f;
        nameLabel.OffsetLeft = 4f;
        nameLabel.OffsetRight = -4f;

        // 静态金边（非当前回合）
        var normalBorder = new Panel
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Position = Vector2.Zero,
            Size = new Vector2(AvatarCardWidth, AvatarPortraitHeight),
        };
        normalBorder.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            DrawCenter = false,
            BorderColor = NormalBorderGold,
            BorderWidthLeft = 2,
            BorderWidthTop = 2,
            BorderWidthRight = 2,
            BorderWidthBottom = 2,
            CornerRadiusTopLeft = AvatarCardCornerRadius,
            CornerRadiusTopRight = AvatarCardCornerRadius,
            CornerRadiusBottomLeft = AvatarCardCornerRadius,
            CornerRadiusBottomRight = AvatarCardCornerRadius,
        });
        outer.AddChild(normalBorder);

        // 玉翠流光边框（当前回合）
        var flowMat = new ShaderMaterial { Shader = _flowingBorderShader };
        flowMat.SetShaderParameter("rect_size", new Vector2(AvatarCardWidth, AvatarPortraitHeight));
        flowMat.SetShaderParameter("corner_radius", (float)AvatarCardCornerRadius);
        flowMat.SetShaderParameter("border_width", FlowBorderWidth);
        flowMat.SetShaderParameter("speed", FlowBorderSpeed);
        flowMat.SetShaderParameter("tail_length", FlowBorderTailLength);
        flowMat.SetShaderParameter("base_color", FlowBorderBaseColor);
        flowMat.SetShaderParameter("highlight_color", FlowBorderHighlightColor);
        var activeFlowBorder = new ColorRect
        {
            Visible = false,
            Color = Colors.White,
            Material = flowMat,
            MouseFilter = MouseFilterEnum.Ignore,
            Position = Vector2.Zero,
            Size = new Vector2(AvatarCardWidth, AvatarPortraitHeight),
        };
        outer.AddChild(activeFlowBorder);

        // 骑底边分数胶囊（86×22）
        const float pillW = 86f;
        const float pillH = 22f;
        var scorePill = new Panel
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Position = new Vector2((AvatarCardWidth - pillW) * 0.5f, AvatarPortraitHeight - 11f),
            Size = new Vector2(pillW, pillH),
        };
        scorePill.AddThemeStyleboxOverride("panel", _normalScorePillStyle);
        outer.AddChild(scorePill);

        var scoreLabel = new Label
        {
            ThemeTypeVariation = "ScoreLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        scoreLabel.AddThemeFontSizeOverride("font_size", 15);
        scoreLabel.AddThemeColorOverride("font_color", ScorePositiveColor);
        scoreLabel.AddThemeColorOverride("font_outline_color", ScoreOutlineColor);
        scoreLabel.AddThemeConstantOverride("outline_size", 3);
        scorePill.AddChild(scoreLabel);
        scoreLabel.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // 角标（不裁剪，探出圆角边框外）
        var bankerMark = new TextureRect
        {
            Visible = false,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
            Texture = _bankerTex,
            Position = new Vector2(-6f, -6f),
            Size = new Vector2(26f, 26f),
        };
        outer.AddChild(bankerMark);

        var botMark = new BotBadgeIcon
        {
            Visible = false,
            Position = new Vector2(AvatarCardWidth - 32f + 8f, -10f),
            Size = new Vector2(32f, 32f),
        };
        botMark.Configure(_textures);
        outer.AddChild(botMark);

        var offlineMark = new Control
        {
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
            Position = new Vector2(AvatarCardWidth - 34f + 4f, 51f),
            Size = new Vector2(34f, 20f),
        };
        outer.AddChild(offlineMark);

        var offlineIcon = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
            Texture = _offlineTex,
        };
        offlineMark.AddChild(offlineIcon);
        offlineIcon.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var stateBadge = new Label
        {
            Visible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        stateBadge.AddThemeFontSizeOverride("font_size", 12);
        stateBadge.AddThemeColorOverride("font_color", ActiveNameColor);
        stateBadge.AddThemeColorOverride("font_outline_color", Colors.Black);
        stateBadge.AddThemeConstantOverride("outline_size", 3);
        var statePill = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Position = new Vector2(8f, 0f),
            Size = new Vector2(26f, 20f),
        };
        var pillStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.08f, 0.16f, 0.12f, 0.90f),
            BorderColor = new Color(0.85f, 0.72f, 0.35f, 0.90f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 6,
            CornerRadiusTopRight = 6,
            CornerRadiusBottomLeft = 6,
            CornerRadiusBottomRight = 6,
        };
        statePill.AddThemeStyleboxOverride("panel", pillStyle);
        statePill.AddChild(stateBadge);
        offlineMark.AddChild(statePill);

        var roundContinueBadgePanel = new PanelContainer
        {
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = 2,
            Position = new Vector2(18f, 44f),
            Size = new Vector2(60f, 20f),
        };
        roundContinueBadgePanel.AddThemeStyleboxOverride("panel", BuildRoundContinueBadgeStyle(SettlingBadgeColor));
        var roundContinueBadgeLabel = new Label
        {
            MouseFilter = MouseFilterEnum.Ignore,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        roundContinueBadgeLabel.AddThemeFontSizeOverride("font_size", 11);
        roundContinueBadgeLabel.AddThemeColorOverride("font_color", Colors.White);
        roundContinueBadgeLabel.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.72f));
        roundContinueBadgeLabel.AddThemeConstantOverride("outline_size", 2);
        roundContinueBadgePanel.AddChild(roundContinueBadgeLabel);
        outer.AddChild(roundContinueBadgePanel);

        return new PlayerWidgets
        {
            Avatar = avatar,
            NormalBorder = normalBorder,
            ActiveFlowBorder = activeFlowBorder,
            ScorePill = scorePill,
            Name = nameLabel,
            Score = scoreLabel,
            BankerMark = bankerMark,
            BotMark = botMark,
            OfflineMark = offlineMark,
            OfflineIcon = offlineIcon,
            StateBadge = stateBadge,
            RoundContinueBadgePanel = roundContinueBadgePanel,
            RoundContinueBadgeLabel = roundContinueBadgeLabel,
            Hand = root.GetNode<BoxContainer>(handPath),
            Melds = root.GetNode<BoxContainer>(meldsPath),
            Discards = root.GetNode<Control>(discardsPath),
            Revealed = root.GetNode<BoxContainer>(revealedPath),
        };
    }

    private void Apply(TableViewState state)
    {
        bool hasBanner = !string.IsNullOrWhiteSpace(state.SpectatorModeLabel);
        _spectatorBanner.Visible = hasBanner;
        if (hasBanner)
        {
            _spectatorLabel.Text = state.SpectatorModeLabel;
        }

        _roundNum.Text = Math.Clamp(state.TotalRounds + 1 - Math.Max(1, (int)state.RoundNo), 1, state.TotalRounds).ToString();
        _timerLabel.Text = state.CountdownSeconds >= 0 ? state.CountdownSeconds.ToString("D2") : "--";
        _compassRotor.RotationDegrees = state.ViewerSeat < SeatCount ? state.ViewerSeat * 90f : 0f;
        UpdateJokerBadge(state.JokerTile, state.JokerIndicatorTile);

        ushort? highlightedTypeId = !_dealActive
            && state.ViewerSeat != byte.MaxValue
            && state.SelectedTileId is { } selId
            && FindHandType(state, selId) is { } selType
            ? selType.Id
            : null;

        byte flySeat = byte.MaxValue;
        TileView flyTile = default;
        Vector2 flyStartGlobalCenter = Vector2.Zero;
        if (!_dealActive
            && _animations is { Suppressed: false }
            && _lastState is { } prevState
            && prevState.RoundNo == state.RoundNo
            && state.LastDiscardTileId is { } newDiscardId
            && newDiscardId != prevState.LastDiscardTileId)
        {
            for (int rel = 0; rel < Math.Min(SeatCount, Math.Min(state.Players.Count, prevState.Players.Count)); rel++)
            {
                IReadOnlyList<TileView> currDiscards = state.Players[rel].Discards;
                IReadOnlyList<TileView> prevDiscards = prevState.Players[rel].Discards;
                if (currDiscards.Count == 0 || currDiscards[^1].Id != newDiscardId)
                {
                    continue;
                }

                bool isNew = currDiscards.Count > prevDiscards.Count
                    || prevDiscards.Count == 0
                    || prevDiscards[^1].Id != newDiscardId;
                if (!isNew)
                {
                    continue;
                }

                flySeat = (byte)rel;
                flyTile = currDiscards[^1];
                flyStartGlobalCenter = CaptureDiscardStartGlobalCenter((byte)rel, newDiscardId);
                break;
            }
        }

        if (flySeat != byte.MaxValue)
        {
            StopDiscardFly();
        }
        else if (_discardFlyTileId != 0
            && _discardFlyGhost is not null
            && GodotObject.IsInstanceValid(_discardFlyGhost)
            && _discardFlyGhost.GetParent() is { } oldParent
            && !ReferenceEquals(oldParent, _skillFxLayer))
        {
            oldParent.RemoveChild(_discardFlyGhost);
            _skillFxLayer.AddChild(_discardFlyGhost);
        }

        Control? flyTargetNode = null;
        Control? reboundFlyTarget = null;
        int activeDir = -1;
        int hiddenWallTiles = 0;
        for (int relativeSeat = 0; relativeSeat < Math.Min(SeatCount, state.Players.Count); relativeSeat++)
        {
            PlayerView player = state.Players[relativeSeat];
            PlayerWidgets widgets = _players[relativeSeat];

            if (player.IsCurrent)
            {
                activeDir = player.Seat;
            }

            widgets.Avatar.Texture = _textures.GetAvatar(player.AvatarId);
            widgets.NormalBorder.Visible = !player.IsCurrent;
            widgets.ActiveFlowBorder.Visible = player.IsCurrent;
            widgets.ScorePill.AddThemeStyleboxOverride("panel", player.IsCurrent ? _activeScorePillStyle : _normalScorePillStyle);
            widgets.Name.Text = player.Name;
            widgets.Name.AddThemeColorOverride("font_color", player.IsCurrent ? ActiveNameColor : NormalNameColor);
            widgets.Score.Text = FormatSigned(player.Score);
            widgets.Score.AddThemeColorOverride("font_color", player.Score >= 0 ? ScorePositiveColor : ScoreNegativeColor);
            widgets.BankerMark.Visible = player.IsBanker && relativeSeat != _hiddenBankerRelativeSeat;
            if (!_bankerIntroActive && player.IsBanker)
            {
                _lastBankerRelativeSeat = (byte)relativeSeat;
            }

            ApplyOfflineState(widgets, player);
            bool isSpectatorView = state.ViewerSeat == byte.MaxValue;
            ApplyMelds((byte)relativeSeat, widgets.Melds, player, highlightedTypeId, isSpectatorView);
            ushort? captureId = flySeat != byte.MaxValue
                ? (relativeSeat == flySeat ? flyTile.Id : null)
                : (_discardFlyTileId != 0 ? _discardFlyTileId : null);
            Control? captured = ApplyDiscards(
                (byte)relativeSeat,
                widgets.Discards,
                player.Discards,
                state.LastDiscardTileId,
                highlightedTypeId,
                captureId);
            if (captured is not null)
            {
                if (flySeat != byte.MaxValue)
                {
                    flyTargetNode = captured;
                }
                else
                {
                    reboundFlyTarget = captured;
                }
            }

            if (player.RevealedTiles.Count > 0)
            {
                ClearChildren(widgets.Revealed);
                widgets.Revealed.Visible = false;
                if (relativeSeat == 0)
                {
                    _handWidgets.Clear();
                    _lastSelectedTileId = null;
                }

                ApplyRevealedInHand((byte)relativeSeat, widgets.Hand, player.RevealedTiles, isSpectatorView);
                continue;
            }

            ClearChildren(widgets.Revealed);
            widgets.Revealed.Visible = false;

            int fullCount = GetFullHandCount(relativeSeat, state, player);
            int maxVisible = _dealActive
                ? Math.Min(fullCount, _dealVisibleCounts[relativeSeat] + (_dealShowBankerDraw && player.IsBanker ? 1 : 0))
                : fullCount;
            if (_dealActive)
            {
                hiddenWallTiles += fullCount - maxVisible;
            }

            if (relativeSeat == 0)
            {
                ApplySeatZeroHand(state, player, widgets.Hand, maxVisible);
            }
            else
            {
                ApplyOtherSeatHand((byte)relativeSeat, player, widgets.Hand, maxVisible);
            }
        }

        _wallNum.Text = (state.WallCount + hiddenWallTiles).ToString();
        FitSelfHandRow();
        FitTopHandRow();
        FitSideHandColumn(_rightHandColumn, RightSideHandMaxHeight);
        FitSideHandColumn(_leftHandColumn, LeftSideHandMaxHeight);
        UpdateActiveDirLight(activeDir);
        ApplyHorses(state.HorseTiles);
        ApplyActions(state);
        ApplyTenpai(state);

        if (flyTargetNode is not null)
        {
            ScheduleDiscardFly(flySeat, flyTile, flyStartGlobalCenter, flyTargetNode);
        }
        else if (_discardFlyTileId != 0)
        {
            if (reboundFlyTarget is not null)
            {
                SetTargetTileContentVisible(reboundFlyTarget, false);
                _discardFlyTarget = reboundFlyTarget;
                if (_discardFlyGhost is not null
                    && GodotObject.IsInstanceValid(_discardFlyGhost)
                    && _discardFlyGhost.GetParent() is { } currentParent
                    && !ReferenceEquals(currentParent, reboundFlyTarget))
                {
                    currentParent.RemoveChild(_discardFlyGhost);
                    reboundFlyTarget.AddChild(_discardFlyGhost);
                }
            }
            else
            {
                StopDiscardFly();
            }
        }
    }

    private Vector2 CaptureDiscardStartGlobalCenter(byte relativeSeat, ushort tileId)
    {
        if (relativeSeat == 0)
        {
            for (int index = 0; index < _handWidgets.Count; index++)
            {
                (Control control, HandTileView view) = _handWidgets[index];
                if (view.Id == tileId && GodotObject.IsInstanceValid(control))
                {
                    return control.GetGlobalRect().GetCenter();
                }
            }
        }

        BoxContainer hand = _players[relativeSeat % SeatCount].Hand;
        if (GodotObject.IsInstanceValid(hand))
        {
            return hand.GetGlobalRect().GetCenter();
        }

        return Vector2.Zero;
    }

    private void ScheduleDiscardFly(byte relativeSeat, TileView tile, Vector2 startGlobalCenter, Control targetNode)
    {
        StopDiscardFly();
        if (!GodotObject.IsInstanceValid(targetNode) || !GodotObject.IsInstanceValid(_skillFxLayer))
        {
            return;
        }

        int generation = ++_discardFlyGeneration;
        _discardFlyTileId = tile.Id;
        _discardFlyTarget = targetNode;
        SetTargetTileContentVisible(targetNode, false);
        Callable.From(() => LaunchDiscardFly(generation, relativeSeat, tile, startGlobalCenter)).CallDeferred();
    }

    private void LaunchDiscardFly(int generation, byte relativeSeat, TileView tile, Vector2 startGlobalCenter)
    {
        if (generation != _discardFlyGeneration || !GodotObject.IsInstanceValid(this))
        {
            return;
        }

        Control? targetNode = _discardFlyTarget;
        if (targetNode is null
            || !GodotObject.IsInstanceValid(targetNode)
            || !GodotObject.IsInstanceValid(_skillFxLayer)
            || _animations is { Suppressed: true })
        {
            StopDiscardFly();
            return;
        }

        Vector2 targetSize = targetNode.Size.X > 1f && targetNode.Size.Y > 1f
            ? targetNode.Size
            : (relativeSeat is 1 or 3 ? SideFlatTileSize : HorzFlatTileSize);
        Transform2D inv = targetNode.GetGlobalTransformWithCanvas().AffineInverse();
        Vector2 startCenterLocal = inv * startGlobalCenter;
        Vector2 startTopLeft = startCenterLocal - targetSize * 0.5f;

        Control ghost = CreateTileNode(relativeSeat, TileSpritePose.Flat, tile.Type, targetSize, tile.IsJoker);
        ghost.MouseFilter = MouseFilterEnum.Ignore;
        ghost.Size = targetSize;
        ghost.PivotOffset = targetSize * 0.5f;
        ghost.Position = startTopLeft;
        ghost.Scale = new Vector2(DiscardFlyStartScale, DiscardFlyStartScale);
        targetNode.AddChild(ghost);
        _discardFlyGhost = ghost;

        Tween tween = CreateTween();
        tween.SetParallel(true);
        tween.TweenProperty(ghost, "position", Vector2.Zero, DiscardFlyDurationSeconds)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        tween.TweenProperty(ghost, "scale", Vector2.One, DiscardFlyDurationSeconds)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        tween.Chain().TweenCallback(Callable.From(() =>
        {
            if (generation != _discardFlyGeneration)
            {
                return;
            }

            if (_discardFlyTarget is not null && GodotObject.IsInstanceValid(_discardFlyTarget))
            {
                SetTargetTileContentVisible(_discardFlyTarget, true);
            }

            if (GodotObject.IsInstanceValid(ghost))
            {
                ghost.QueueFree();
            }

            _discardFlyTileId = 0;
            _discardFlyTarget = null;
            _discardFlyGhost = null;
            _discardFlyTween = null;
        }));
        _discardFlyTween = tween;
    }

    private void StopDiscardFly()
    {
        _discardFlyGeneration++;
        if (_discardFlyTween is not null && GodotObject.IsInstanceValid(_discardFlyTween))
        {
            _discardFlyTween.Kill();
        }

        _discardFlyTween = null;
        if (_discardFlyGhost is not null && GodotObject.IsInstanceValid(_discardFlyGhost))
        {
            _discardFlyGhost.QueueFree();
        }

        _discardFlyGhost = null;
        if (_discardFlyTarget is not null && GodotObject.IsInstanceValid(_discardFlyTarget))
        {
            SetTargetTileContentVisible(_discardFlyTarget, true);
        }

        _discardFlyTileId = 0;
        _discardFlyTarget = null;
    }

    private void SetTargetTileContentVisible(Control targetNode, bool visible)
    {
        foreach (Node child in targetNode.GetChildren())
        {
            if (ReferenceEquals(child, _discardFlyGhost))
            {
                continue;
            }

            if (child is CanvasItem item)
            {
                item.Visible = visible;
            }
        }
    }

    private void UpdateActiveDirLight(int activeDir)
    {
        if (activeDir == _activeDirIndex && (activeDir < 0 || (_dirLightTween is not null && GodotObject.IsInstanceValid(_dirLightTween) && _dirLightTween.IsRunning())))
        {
            return;
        }

        StopDirLightTween();
        _activeDirIndex = activeDir;
        if (activeDir < 0 || activeDir >= SeatCount)
        {
            return;
        }

        TextureRect activeLight = _dirLights[activeDir];
        activeLight.Visible = true;
        activeLight.Modulate = Colors.White;

        Tween tween = activeLight.CreateTween().SetLoops();
        tween.TweenProperty(activeLight, "modulate:a", DirLightMinAlpha, DirLightHalfPeriodSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        tween.TweenProperty(activeLight, "modulate:a", 1f, DirLightHalfPeriodSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        _dirLightTween = tween;
    }

    private void StopDirLightTween()
    {
        if (_dirLightTween is not null && GodotObject.IsInstanceValid(_dirLightTween))
        {
            _dirLightTween.Kill();
        }

        _dirLightTween = null;
        _activeDirIndex = -1;
        for (int dir = 0; dir < SeatCount; dir++)
        {
            if (_dirLights[dir] is not null && GodotObject.IsInstanceValid(_dirLights[dir]))
            {
                _dirLights[dir].Visible = false;
                _dirLights[dir].Modulate = Colors.White;
            }
        }
    }

    private static readonly Color SettlingBadgeColor = new(0.84f, 0.50f, 0.10f, 0.94f);
    private static readonly Color ReadyBadgeColor = new(0.11f, 0.62f, 0.36f, 0.94f);

    private static StyleBoxFlat BuildRoundContinueBadgeStyle(Color bgColor) => new()
    {
        BgColor = bgColor,
        BorderColor = Colors.White,
        BorderWidthLeft = 1,
        BorderWidthTop = 1,
        BorderWidthRight = 1,
        BorderWidthBottom = 1,
        CornerRadiusTopLeft = 8,
        CornerRadiusTopRight = 8,
        CornerRadiusBottomLeft = 8,
        CornerRadiusBottomRight = 8,
        ContentMarginLeft = 5,
        ContentMarginRight = 5,
        ContentMarginTop = 1,
        ContentMarginBottom = 1,
    };

    private static void ApplyOfflineState(PlayerWidgets widgets, PlayerView player)
    {
        widgets.BotMark.Visible = player.IsBot;
        if (player.IsBot)
        {
            widgets.OfflineMark.Visible = false;
            ApplyRoundContinueBadge(widgets, RoundContinueBadge.None);
            return;
        }

        if (player.SeatState == SeatState.Online && player.IsOnline)
        {
            widgets.OfflineMark.Visible = false;
            ApplyRoundContinueBadge(widgets, player.RoundContinueBadge);
            return;
        }

        ApplyRoundContinueBadge(widgets, RoundContinueBadge.None);
        widgets.OfflineMark.Visible = true;
        if (player.SeatState == SeatState.Grace || player.SeatState == SeatState.Bot)
        {
            widgets.OfflineIcon.Visible = false;
            widgets.StateBadge.GetParent<Control>().Visible = true;
            widgets.StateBadge.Visible = true;
            widgets.StateBadge.Text = "托";
        }
        else
        {
            widgets.OfflineIcon.Visible = true;
            widgets.StateBadge.GetParent<Control>().Visible = false;
            widgets.StateBadge.Visible = false;
        }
    }

    private static void ApplyRoundContinueBadge(PlayerWidgets widgets, RoundContinueBadge badge)
    {
        if (badge == RoundContinueBadge.None)
        {
            widgets.RoundContinueBadgePanel.Visible = false;
            return;
        }

        widgets.RoundContinueBadgePanel.Visible = true;
        if (badge == RoundContinueBadge.Ready)
        {
            widgets.RoundContinueBadgeLabel.Text = "已准备";
            widgets.RoundContinueBadgePanel.AddThemeStyleboxOverride("panel", BuildRoundContinueBadgeStyle(ReadyBadgeColor));
        }
        else
        {
            widgets.RoundContinueBadgeLabel.Text = "结算中";
            widgets.RoundContinueBadgePanel.AddThemeStyleboxOverride("panel", BuildRoundContinueBadgeStyle(SettlingBadgeColor));
        }
    }

    private static int GetFullHandCount(int relativeSeat, TableViewState state, PlayerView player)
    {
        if (relativeSeat == 0 && state.ViewerSeat != byte.MaxValue)
        {
            return state.Hand.Count;
        }

        return player.HandTiles.Count > 0 ? player.HandTiles.Count : player.HandCount;
    }

    private void ApplySeatZeroHand(TableViewState state, PlayerView player0, BoxContainer container, int maxVisible)
    {
        ClearChildren(container);
        _handWidgets.Clear();

        int horzSpacer = DrawGapPixels - HorzHandSeparation;
        bool dealShowDrawGap = _dealActive && _dealShowBankerDraw && player0.IsBanker;
        if (state.ViewerSeat == byte.MaxValue)
        {
            // 观战视角：全知显示 0 号位正面倒牌，身份盲显示 0 号位牌背。
            if (player0.HandTiles.Count > 0)
            {
                int count = Math.Min(player0.HandTiles.Count, maxVisible);
                bool hasDrawGap = _dealActive
                    ? (dealShowDrawGap && count == player0.HandTiles.Count && count >= 2)
                    : HasTailDrawGap(player0.HandTiles, player0.LastDrawnTileId);
                for (int index = 0; index < count; index++)
                {
                    if (hasDrawGap && index == count - 1)
                    {
                        container.AddChild(CreateHorizontalSpacer(horzSpacer));
                    }

                    TileView tile = player0.HandTiles[index];
                    container.AddChild(CreateTileNode(0, TileSpritePose.Flat, tile.Type, SelfSpectatorTileSize, tile.IsJoker));
                }
            }
            else
            {
                int count = Math.Min(player0.HandCount, maxVisible);
                bool hasDrawGap = _dealActive
                    ? (dealShowDrawGap && count == player0.HandCount && count >= 2)
                    : (player0.HasDrawnTile && player0.HandCount >= 2);
                for (int index = 0; index < count; index++)
                {
                    if (hasDrawGap && index == count - 1)
                    {
                        container.AddChild(CreateHorizontalSpacer(horzSpacer));
                    }

                    container.AddChild(CreateTileNode(0, TileSpritePose.BackStanding, BackPlaceholderType, SelfSpectatorTileSize));
                }
            }

            return;
        }

        int selfHorzSpacer = SelfDrawGapPixels - HorzHandSeparation;
        int selfCount = Math.Min(state.Hand.Count, maxVisible);
        bool drawGap = _dealActive
            ? (dealShowDrawGap && selfCount == state.Hand.Count && selfCount >= 2)
            : HasTailDrawGap(state.Hand, player0.LastDrawnTileId);
        ushort? prevSelected = _lastSelectedTileId;
        ushort? nextSelected = _dealActive ? null : state.SelectedTileId;
        bool selectionChanged = prevSelected != nextSelected;
        _lastSelectedTileId = nextSelected;
        for (int index = 0; index < selfCount; index++)
        {
            if (drawGap && index == selfCount - 1)
            {
                container.AddChild(CreateHorizontalSpacer(selfHorzSpacer));
            }

            HandTileView tile = state.Hand[index];
            bool selected = nextSelected == tile.Id;
            bool wasSelected = prevSelected == tile.Id;
            (Control slot, Control hitTarget) = CreateInteractiveSelfTile(tile, selected, selectionChanged && (selected || wasSelected), wasSelected);
            if (!_dealActive && state.Tenpai is { Phase: TenpaiPhase.Discarding } tenpai && tenpai.DiscardHints.ContainsKey(tile.Type.Id))
            {
                AddTenpaiSign(hitTarget);
            }

            container.AddChild(slot);
            if (!_dealActive)
            {
                _handWidgets.Add((hitTarget, tile));
            }
        }
    }

    private void ApplyOtherSeatHand(byte relativeSeat, PlayerView player, BoxContainer container, int maxVisible)
    {
        ClearChildren(container);

        bool vertical = relativeSeat is 1 or 3;
        bool drawAtHead = relativeSeat is 1 or 2;
        bool hasFaceUp = player.HandTiles.Count > 0;
        bool dealShowDrawGap = _dealActive && _dealShowBankerDraw && player.IsBanker;
        int separation = vertical
            ? (hasFaceUp ? SideHandFlatSeparation : SideBackSeparation)
            : HorzHandSeparation;
        if (vertical)
        {
            container.AddThemeConstantOverride("separation", separation);
        }

        int spacerExtent = DrawGapPixels - separation;
        if (hasFaceUp)
        {
            Vector2 size = vertical ? SideHandFlatTileSize : TopHandTileSize;
            IReadOnlyList<TileView> tiles = player.HandTiles;
            int count = Math.Min(tiles.Count, maxVisible);
            bool drawGap = _dealActive
                ? (dealShowDrawGap && count == tiles.Count && count >= 2)
                : HasTailDrawGap(tiles, player.LastDrawnTileId);
            if (drawAtHead && count > 0)
            {
                if (drawGap)
                {
                    TileView drawn = tiles[count - 1];
                    container.AddChild(CreateTileNode(relativeSeat, TileSpritePose.Flat, drawn.Type, size, drawn.IsJoker));
                    container.AddChild(CreateGapSpacer(vertical, spacerExtent));
                }

                int mainCount = drawGap ? count - 1 : count;
                for (int index = mainCount - 1; index >= 0; index--)
                {
                    TileView tile = tiles[index];
                    container.AddChild(CreateTileNode(relativeSeat, TileSpritePose.Flat, tile.Type, size, tile.IsJoker));
                }

                return;
            }

            for (int index = 0; index < count; index++)
            {
                if (drawGap && index == count - 1)
                {
                    container.AddChild(CreateGapSpacer(vertical, spacerExtent));
                }

                TileView tile = tiles[index];
                container.AddChild(CreateTileNode(relativeSeat, TileSpritePose.Flat, tile.Type, size, tile.IsJoker));
            }
        }
        else
        {
            Vector2 size = vertical ? SideBackTileSize : TopHandTileSize;
            int count = Math.Min(player.HandCount, maxVisible);
            bool drawGap = _dealActive
                ? (dealShowDrawGap && count == player.HandCount && count >= 2)
                : (player.HasDrawnTile && player.HandCount >= 2);
            if (drawAtHead && count > 0)
            {
                if (drawGap)
                {
                    container.AddChild(CreateTileNode(relativeSeat, TileSpritePose.BackStanding, BackPlaceholderType, size));
                    container.AddChild(CreateGapSpacer(vertical, spacerExtent));
                }

                int mainCount = drawGap ? count - 1 : count;
                for (int index = 0; index < mainCount; index++)
                {
                    container.AddChild(CreateTileNode(relativeSeat, TileSpritePose.BackStanding, BackPlaceholderType, size));
                }

                return;
            }

            for (int index = 0; index < count; index++)
            {
                if (drawGap && index == count - 1)
                {
                    container.AddChild(CreateGapSpacer(vertical, spacerExtent));
                }

                container.AddChild(CreateTileNode(relativeSeat, TileSpritePose.BackStanding, BackPlaceholderType, size));
            }
        }
    }

    private void ApplyMelds(byte relativeSeat, BoxContainer container, PlayerView player, ushort? highlightedTypeId, bool isSpectatorView)
    {
        ClearChildren(container);

        bool vertical = relativeSeat is 1 or 3;
        bool reverseOrder = relativeSeat is 1 or 2;
        Vector2 tileSize = vertical
            ? SideMeldTileSize
            : (relativeSeat == 0
                ? (isSpectatorView ? SelfSpectatorMeldTileSize : SelfMeldTileSize)
                : TopMeldTileSize);
        if (player.MeldGroups is { Count: > 0 } groups)
        {
            if (reverseOrder)
            {
                for (int index = groups.Count - 1; index >= 0; index--)
                {
                    container.AddChild(BuildMeldGroupNode(relativeSeat, groups[index], vertical, tileSize, highlightedTypeId));
                }
            }
            else
            {
                foreach (MeldGroupView group in groups)
                {
                    container.AddChild(BuildMeldGroupNode(relativeSeat, group, vertical, tileSize, highlightedTypeId));
                }
            }
        }
        else if (reverseOrder)
        {
            for (int index = player.Melds.Count - 1; index >= 0; index--)
            {
                TileView tile = player.Melds[index];
                bool match = highlightedTypeId is { } hlId && tile.Type.Id == hlId;
                container.AddChild(CreateTileNode(relativeSeat, TileSpritePose.Flat, tile.Type, tileSize, tile.IsJoker, showMatchHighlight: match));
            }
        }
        else
        {
            foreach (TileView tile in player.Melds)
            {
                bool match = highlightedTypeId is { } hlId && tile.Type.Id == hlId;
                container.AddChild(CreateTileNode(relativeSeat, TileSpritePose.Flat, tile.Type, tileSize, tile.IsJoker, showMatchHighlight: match));
            }
        }

        container.Visible = container.GetChildCount() > 0;
    }

    private Control BuildMeldGroupNode(byte relativeSeat, MeldGroupView group, bool vertical, Vector2 tileSize, ushort? highlightedTypeId)
    {
        int separation = vertical ? -14 : -1;
        bool showBadge = group.Kind is MeldKind.Pong or MeldKind.KongExposed
            && group.TargetRelativeSeat < GameState.PlayerCount;
        float badgeDiameter = relativeSeat == 2 ? 17f : 22f;

        if (group.Kind is MeldKind.KongExposed or MeldKind.KongSupplement && group.Tiles.Count == 4)
        {
            Vector2 wrapperSize = vertical
                ? new Vector2(tileSize.X, tileSize.Y * 3 + separation * 2)
                : new Vector2(tileSize.X * 3 + separation * 2, tileSize.Y);
            var wrapper = new Control
            {
                CustomMinimumSize = wrapperSize,
                MouseFilter = MouseFilterEnum.Ignore,
                ClipContents = false,
            };

            BoxContainer baseBox = vertical
                ? new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore }
                : new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            baseBox.AddThemeConstantOverride("separation", separation);
            baseBox.Position = Vector2.Zero;
            baseBox.Size = wrapperSize;
            for (int index = 0; index < 3; index++)
            {
                baseBox.AddChild(CreateMeldTileNode(relativeSeat, group.Tiles[index], tileSize, highlightedTypeId));
            }

            wrapper.AddChild(baseBox);

            Control topTile = CreateMeldTileNode(relativeSeat, group.Tiles[3], tileSize, highlightedTypeId);
            topTile.Size = tileSize;
            float lift = relativeSeat == 0 ? 14f : 9f;
            topTile.Position = vertical
                ? new Vector2(0f, (wrapperSize.Y - tileSize.Y) * 0.5f - lift)
                : new Vector2((wrapperSize.X - tileSize.X) * 0.5f, -lift);
            wrapper.AddChild(topTile);

            if (showBadge)
            {
                var badge = new MeldDirectionBadge();
                badge.Configure(group.TargetRelativeSeat, isExposedKong: true, badgeDiameter);
                badge.Position = topTile.Position + new Vector2(
                    (tileSize.X - badgeDiameter) * 0.5f,
                    tileSize.Y * (vertical ? 0.54f : 0.64f) - badgeDiameter * 0.5f);
                wrapper.AddChild(badge);
            }

            return wrapper;
        }

        BoxContainer groupBox = vertical
            ? new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore }
            : new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        groupBox.AddThemeConstantOverride("separation", separation);
        foreach (TileView tile in group.Tiles)
        {
            groupBox.AddChild(CreateMeldTileNode(relativeSeat, tile, tileSize, highlightedTypeId));
        }

        if (showBadge && group.Kind == MeldKind.Pong && group.Tiles.Count == 3)
        {
            Vector2 wrapperSize = vertical
                ? new Vector2(tileSize.X, tileSize.Y * 3 + separation * 2)
                : new Vector2(tileSize.X * 3 + separation * 2, tileSize.Y);
            var wrapper = new Control
            {
                CustomMinimumSize = wrapperSize,
                MouseFilter = MouseFilterEnum.Ignore,
                ClipContents = false,
            };
            groupBox.Position = Vector2.Zero;
            groupBox.Size = wrapperSize;
            wrapper.AddChild(groupBox);

            var badge = new MeldDirectionBadge();
            badge.Configure(group.TargetRelativeSeat, isExposedKong: false, badgeDiameter);
            float badgeX = (wrapperSize.X - badgeDiameter) * 0.5f;
            float badgeY = vertical
                ? (tileSize.Y + separation) + (tileSize.Y + separation) * 0.55f - badgeDiameter * 0.5f
                : tileSize.Y * 0.64f - badgeDiameter * 0.5f;
            badge.Position = new Vector2(badgeX, badgeY);
            wrapper.AddChild(badge);
            return wrapper;
        }

        return groupBox;
    }

    private Control CreateMeldTileNode(byte relativeSeat, TileView tile, Vector2 tileSize, ushort? highlightedTypeId)
    {
        TileSpritePose pose = tile.IsBack ? TileSpritePose.BackFlat : TileSpritePose.Flat;
        TileType type = tile.IsBack ? BackPlaceholderType : tile.Type;
        bool match = !tile.IsBack && highlightedTypeId is { } hlId && tile.Type.Id == hlId;
        return CreateTileNode(relativeSeat, pose, type, tileSize, tile.IsJoker && !tile.IsBack, showMatchHighlight: match);
    }

    private Control? ApplyDiscards(
        byte relativeSeat,
        Control container,
        IReadOnlyList<TileView> discards,
        ushort? lastDiscardTileId,
        ushort? highlightedTypeId,
        ushort? captureTileId = null)
    {
        ClearChildren(container);
        if (container is Container layoutContainer)
        {
            layoutContainer.QueueSort();
        }

        Control? captured = null;
        if (relativeSeat == 0)
        {
            int rowCount = (discards.Count + HorzDiscardTilesPerRow - 1) / HorzDiscardTilesPerRow;
            for (int rowIndex = 0; rowIndex < rowCount; rowIndex++)
            {
                var row = new HBoxContainer
                {
                    MouseFilter = MouseFilterEnum.Ignore,
                    Alignment = BoxContainer.AlignmentMode.Begin,
                };
                row.AddThemeConstantOverride("separation", HorzHandSeparation);
                container.AddChild(row);
                container.MoveChild(row, 0);

                int start = rowIndex * HorzDiscardTilesPerRow;
                int end = Math.Min(discards.Count, start + HorzDiscardTilesPerRow);
                for (int index = start; index < end; index++)
                {
                    TileView tile = discards[index];
                    bool isLast = lastDiscardTileId is { } lastId && tile.Id == lastId;
                    bool match = highlightedTypeId is { } hlId && tile.Type.Id == hlId;
                    Control node = CreateTileNode(
                        relativeSeat,
                        TileSpritePose.Flat,
                        tile.Type,
                        HorzFlatTileSize,
                        tile.IsJoker,
                        showDiscardMarker: isLast,
                        showMatchHighlight: match);
                    row.AddChild(node);
                    if (captureTileId is { } capId && tile.Id == capId)
                    {
                        captured = node;
                    }
                }
            }

            return captured;
        }

        if (relativeSeat == 2)
        {
            for (int index = 0; index < discards.Count; index++)
            {
                TileView tile = discards[index];
                bool isLast = lastDiscardTileId is { } lastId && tile.Id == lastId;
                bool match = highlightedTypeId is { } hlId && tile.Type.Id == hlId;
                Control node = CreateTileNode(
                    relativeSeat,
                    TileSpritePose.Flat,
                    tile.Type,
                    HorzFlatTileSize,
                    tile.IsJoker,
                    showDiscardMarker: isLast,
                    showMatchHighlight: match);
                container.AddChild(node);
                if (captureTileId is { } capId && tile.Id == capId)
                {
                    captured = node;
                }
            }

            return captured;
        }

        int columnCount = (discards.Count + SideDiscardTilesPerColumn - 1) / SideDiscardTilesPerColumn;
        for (int colIndex = 0; colIndex < columnCount; colIndex++)
        {
            var col = new VBoxContainer
            {
                MouseFilter = MouseFilterEnum.Ignore,
                Alignment = relativeSeat == 1 ? BoxContainer.AlignmentMode.End : BoxContainer.AlignmentMode.Begin,
            };
            col.AddThemeConstantOverride("separation", SideFlatSeparation);
            container.AddChild(col);
            if (relativeSeat == 1)
            {
                container.MoveChild(col, 0);
            }

            int start = colIndex * SideDiscardTilesPerColumn;
            int end = Math.Min(discards.Count, start + SideDiscardTilesPerColumn);
            for (int index = start; index < end; index++)
            {
                TileView tile = discards[index];
                bool isLast = lastDiscardTileId is { } lastId && tile.Id == lastId;
                bool match = highlightedTypeId is { } hlId && tile.Type.Id == hlId;
                Control node = CreateTileNode(
                    relativeSeat,
                    TileSpritePose.Flat,
                    tile.Type,
                    SideFlatTileSize,
                    tile.IsJoker,
                    showDiscardMarker: isLast,
                    showMatchHighlight: match);
                col.AddChild(node);
                if (relativeSeat == 1)
                {
                    col.MoveChild(node, 0);
                }

                if (captureTileId is { } capId && tile.Id == capId)
                {
                    captured = node;
                }
            }
        }

        return captured;
    }

    private void ApplyRevealedInHand(byte relativeSeat, BoxContainer container, IReadOnlyList<TileView> revealed, bool isSpectatorView)
    {
        ClearChildren(container);
        if (revealed.Count == 0)
        {
            return;
        }

        bool hasWinningTail = revealed.Count >= 2 && revealed[revealed.Count - 1].IsWinning;
        if (relativeSeat == 0)
        {
            Vector2 selfRevealedSize = isSpectatorView ? SelfSpectatorTileSize : SelfRevealedTileSize;
            int horzSpacer = DrawGapPixels - HorzHandSeparation;
            for (int index = 0; index < revealed.Count; index++)
            {
                if (hasWinningTail && index == revealed.Count - 1)
                {
                    container.AddChild(CreateHorizontalSpacer(horzSpacer));
                }

                TileView tile = revealed[index];
                container.AddChild(CreateTileNode(
                    relativeSeat,
                    TileSpritePose.Flat,
                    tile.Type,
                    selfRevealedSize,
                    tile.IsJoker,
                    showWinningMarker: tile.IsWinning));
            }

            return;
        }

        bool vertical = relativeSeat is 1 or 3;
        bool drawAtHead = relativeSeat is 1 or 2;
        int separation = vertical ? SideFlatSeparation : HorzHandSeparation;
        if (vertical)
        {
            container.AddThemeConstantOverride("separation", separation);
        }

        Vector2 tileSize = vertical ? SideFlatTileSize : TopHandTileSize;
        int spacerExtent = DrawGapPixels - separation;

        if (drawAtHead)
        {
            if (hasWinningTail)
            {
                TileView winning = revealed[revealed.Count - 1];
                container.AddChild(CreateTileNode(
                    relativeSeat,
                    TileSpritePose.Flat,
                    winning.Type,
                    tileSize,
                    winning.IsJoker,
                    showWinningMarker: true));
                container.AddChild(CreateGapSpacer(vertical, spacerExtent));
            }

            int mainCount = hasWinningTail ? revealed.Count - 1 : revealed.Count;
            for (int index = mainCount - 1; index >= 0; index--)
            {
                TileView tile = revealed[index];
                container.AddChild(CreateTileNode(
                    relativeSeat,
                    TileSpritePose.Flat,
                    tile.Type,
                    tileSize,
                    tile.IsJoker,
                    showWinningMarker: tile.IsWinning));
            }

            return;
        }

        for (int index = 0; index < revealed.Count; index++)
        {
            if (hasWinningTail && index == revealed.Count - 1)
            {
                container.AddChild(CreateGapSpacer(vertical, spacerExtent));
            }

            TileView tile = revealed[index];
            container.AddChild(CreateTileNode(
                relativeSeat,
                TileSpritePose.Flat,
                tile.Type,
                tileSize,
                tile.IsJoker,
                showWinningMarker: tile.IsWinning));
        }
    }

    private void ApplyHorses(IReadOnlyList<TileView>? horseTiles)
    {
        ClearChildren(_horseZone);
        if (horseTiles is null || horseTiles.Count == 0)
        {
            _horseZone.Visible = false;
            return;
        }

        _horseZone.Visible = true;
        foreach (TileView horse in horseTiles)
        {
            Control tileNode = CreateTileNode(
                0,
                TileSpritePose.Flat,
                horse.Type,
                HorseTileSize,
                horse.IsJoker,
                showHorseHighlight: horse.IsWinning);
            _horseZone.AddChild(tileNode);
        }
    }

    private void StopActionsTween()
    {
        if (_actionsTween is not null && GodotObject.IsInstanceValid(_actionsTween))
        {
            _actionsTween.Kill();
        }

        _actionsTween = null;
        UpdateWinButtonPulse(false);
        _actionsWereVisible = false;
        if (_actionsRoot is not null && GodotObject.IsInstanceValid(_actionsRoot))
        {
            _actionsRoot.OffsetLeft = _actionsRestOffsetLeft;
            _actionsRoot.OffsetRight = _actionsRestOffsetRight;
            _actionsRoot.Modulate = Colors.White;
        }
    }

    private void UpdateWinButtonPulse(bool winVisible)
    {
        if (!_actionButtons.TryGetValue(CommandVerb.Win, out BaseButton? winButton) || !GodotObject.IsInstanceValid(winButton))
        {
            return;
        }

        if (!winVisible || _animations is { Suppressed: true })
        {
            if (_winPulseTween is not null && GodotObject.IsInstanceValid(_winPulseTween))
            {
                _winPulseTween.Kill();
            }

            _winPulseTween = null;
            winButton.Scale = Vector2.One;
            winButton.Modulate = Colors.White;
            return;
        }

        if (_winPulseTween is not null && GodotObject.IsInstanceValid(_winPulseTween) && _winPulseTween.IsRunning())
        {
            return;
        }

        winButton.PivotOffset = winButton.CustomMinimumSize * 0.5f;
        Tween pulse = winButton.CreateTween().SetLoops();
        pulse.TweenProperty(winButton, "scale", new Vector2(1.09f, 1.09f), 0.45f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        pulse.Parallel().TweenProperty(winButton, "modulate", new Color(1.16f, 1.12f, 1.04f, 1f), 0.45f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        pulse.Chain().TweenProperty(winButton, "scale", Vector2.One, 0.45f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        pulse.Parallel().TweenProperty(winButton, "modulate", Colors.White, 0.45f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        _winPulseTween = pulse;
    }

    private void ApplyActions(TableViewState state)
    {
        if (_forceActionsHidden || _dealActive || state.ViewerSeat == byte.MaxValue)
        {
            StopActionsTween();
            _actionsRoot.Visible = false;
            foreach (BaseButton button in _actionButtons.Values)
            {
                button.Visible = false;
                button.Disabled = true;
            }

            return;
        }

        bool anyVisible = false;
        foreach ((CommandVerb verb, BaseButton button) in _actionButtons)
        {
            bool enabled = Contains(state.EnabledActions, verb);
            button.Visible = enabled;
            button.Disabled = !enabled;
            anyVisible |= enabled;
        }

        if (!anyVisible)
        {
            StopActionsTween();
            _actionsRoot.Visible = false;
            return;
        }

        bool becameVisible = !_actionsWereVisible;
        _actionsWereVisible = true;
        _actionsRoot.Visible = true;
        if (_actionButtons.TryGetValue(CommandVerb.Win, out BaseButton? winControl)
            && winControl is TextureButton winButton)
        {
            _robKongButtonTexture ??= _textures.Get("art/skills/ui_button_skill_rob_kong.png");
            winButton.TextureNormal = state.IsRobbingKongPrompt && _robKongButtonTexture is not null
                ? _robKongButtonTexture
                : _winButtonDefaultTexture;
        }

        UpdateWinButtonPulse(Contains(state.EnabledActions, CommandVerb.Win));
        if (!becameVisible || _animations is { Suppressed: true })
        {
            return;
        }

        if (_actionsTween is not null && GodotObject.IsInstanceValid(_actionsTween))
        {
            _actionsTween.Kill();
        }

        _actionsRoot.OffsetLeft = _actionsRestOffsetLeft + ActionsFlyInOffsetX;
        _actionsRoot.OffsetRight = _actionsRestOffsetRight + ActionsFlyInOffsetX;
        _actionsRoot.Modulate = new Color(1f, 1f, 1f, 0f);

        Tween tween = _actionsRoot.CreateTween().SetParallel(true);
        tween.TweenProperty(_actionsRoot, "offset_left", _actionsRestOffsetLeft, ActionsFlyInSeconds)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        tween.TweenProperty(_actionsRoot, "offset_right", _actionsRestOffsetRight, ActionsFlyInSeconds)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        tween.TweenProperty(_actionsRoot, "modulate:a", 1f, ActionsFlyInSeconds)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        _actionsTween = tween;
    }

    /// <summary>在牌上缘居中叠听牌标记，0.5s 往返上下浮动；Tween 绑定在标记节点上，节点释放时终止。</summary>
    private void AddTenpaiSign(Control slot)
    {
        var sign = new TextureRect
        {
            Texture = _textures.GetMark("hand"),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = 3,
            Size = TenpaiSignSize,
            Position = new Vector2((SelfHandTileSize.X - TenpaiSignSize.X) / 2f, -TenpaiSignSize.Y - 2f),
        };
        slot.AddChild(sign);

        float baseY = sign.Position.Y;
        Tween tween = sign.CreateTween().SetLoops();
        tween.TweenProperty(sign, "position:y", baseY - 6f, 0.25).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.InOut);
        tween.TweenProperty(sign, "position:y", baseY, 0.25).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.InOut);
        sign.TreeExiting += tween.Kill;
    }

    /// <summary>按状态刷新胡牌助手弹框与灯泡按钮；显隐规则见听牌提示实施规格 §5。</summary>
    private void ApplyTenpai(TableViewState state)
    {
        if (_dealActive)
        {
            _tenpaiState = null;
            _tipsOpen = false;
            SetTipsButtonShown(false);
            _tenpaiPanel.Visible = false;
            return;
        }

        TenpaiHint? hint = state.ViewerSeat == byte.MaxValue ? null : state.Tenpai;
        _tenpaiState = hint;

        bool tipsWanted = hint is { Phase: TenpaiPhase.Waiting };
        if (!tipsWanted)
        {
            _tipsOpen = false;
        }

        SetTipsButtonShown(tipsWanted);

        IReadOnlyList<TenpaiWait>? shown = null;
        bool isAny = false;
        if (hint is { Phase: TenpaiPhase.Discarding } discarding
            && state.SelectedTileId is { } selectedId
            && FindHandType(state, selectedId) is { } selectedType
            && discarding.DiscardHints.TryGetValue(selectedType.Id, out IReadOnlyList<TenpaiWait>? hints))
        {
            shown = hints;
            isAny = discarding.AnyDiscardTypes is not null && discarding.AnyDiscardTypes.Contains(selectedType.Id);
        }
        else if (hint is { Phase: TenpaiPhase.Waiting } waiting && _tipsOpen)
        {
            shown = waiting.Waits;
            isAny = waiting.IsAnyWait;
        }

        if (shown is null)
        {
            _tenpaiPanel.Visible = false;
            return;
        }

        RebuildTenpaiPanel(shown, isAny);
        _tenpaiPanel.Visible = true;
        _tenpaiPanel.ResetSize();
        Vector2 panelSize = _tenpaiPanel.GetCombinedMinimumSize();
        float halfW = MathF.Round(panelSize.X * 0.5f);
        _tenpaiPanel.OffsetLeft = -halfW;
        _tenpaiPanel.OffsetRight = halfW;
        _tenpaiPanel.OffsetBottom = -148f;
        _tenpaiPanel.OffsetTop = -148f - panelSize.Y;
    }

    private static TileType? FindHandType(TableViewState state, ushort tileId)
    {
        for (int index = 0; index < state.Hand.Count; index++)
        {
            if (state.Hand[index].Id == tileId)
            {
                return state.Hand[index].Type;
            }
        }

        return null;
    }

    private void OnTipsPressed()
    {
        if (!_tipsInteractive || _tenpaiState is not { Phase: TenpaiPhase.Waiting } || _lastState is null)
        {
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _tipsOpen = !_tipsOpen;
        ApplyTenpai(_lastState);
    }

    /// <summary>灯泡按钮出现：0.3s 淡入并从左侧滑入；消失：0.3s 淡出。动画期间不接收点击。</summary>
    private void SetTipsButtonShown(bool shown)
    {
        if (shown == _tipsShown)
        {
            return;
        }

        _tipsShown = shown;
        _tipsInteractive = false;
        _tipsTween?.Kill();
        _tipsTween = _tipsButton.CreateTween();
        if (shown)
        {
            _tipsButton.Visible = true;
            _tipsButton.Modulate = new Color(1f, 1f, 1f, 0f);
            _tipsButton.OffsetLeft = -80f;
            _tipsButton.OffsetRight = -80f + 64f;
            _tipsTween.SetParallel();
            _tipsTween.TweenProperty(_tipsButton, "modulate:a", 1f, TenpaiFadeSeconds);
            _tipsTween.TweenProperty(_tipsButton, "offset_left", TipsRestX, TenpaiFadeSeconds).SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
            _tipsTween.TweenProperty(_tipsButton, "offset_right", TipsRestX + 64f, TenpaiFadeSeconds).SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
            _tipsTween.Chain().TweenCallback(Callable.From(() => _tipsInteractive = _tipsShown));
        }
        else
        {
            _tipsTween.TweenProperty(_tipsButton, "modulate:a", 0f, TenpaiFadeSeconds);
            _tipsTween.TweenCallback(Callable.From(() =>
            {
                if (!_tipsShown)
                {
                    _tipsButton.Visible = false;
                }
            }));
        }
    }

    /// <summary>每次显示前清空重建：标题、网格（每行最多 7 张）与汇总文案；覆盖全部可摸牌种时只显示「任意牌」。</summary>
    private void RebuildTenpaiPanel(IReadOnlyList<TenpaiWait> waits, bool isAny = false)
    {
        ClearChildren(_tenpaiBody);

        var title = new Label
        {
            Text = "胡牌助手",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        title.AddThemeFontSizeOverride("font_size", 20);
        title.AddThemeColorOverride("font_color", TenpaiTitleColor);
        _tenpaiBody.AddChild(title);

        bool any = isAny || waits.Count >= 34;
        var grid = new GridContainer
        {
            Columns = any ? 1 : TenpaiColumns,
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        grid.AddThemeConstantOverride("h_separation", 10);
        grid.AddThemeConstantOverride("v_separation", 10);
        var gridMargin = new MarginContainer { MouseFilter = MouseFilterEnum.Ignore };
        gridMargin.AddThemeConstantOverride("margin_top", 8);
        gridMargin.AddThemeConstantOverride("margin_right", 8);
        gridMargin.AddThemeConstantOverride("margin_left", 2);
        gridMargin.AddThemeConstantOverride("margin_bottom", 2);
        gridMargin.AddChild(grid);
        _tenpaiBody.AddChild(gridMargin);

        int kinds = waits.Count;
        int total = 0;
        foreach (TenpaiWait wait in waits)
        {
            total += wait.Remaining;
        }

        if (any)
        {
            var cell = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
            cell.AddChild(new TextureRect
            {
                Texture = _textures.GetMark("any"),
                CustomMinimumSize = new Vector2(46, 67),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore,
            });
            grid.AddChild(cell);
        }
        else
        {
            foreach (TenpaiWait wait in waits)
            {
                grid.AddChild(CreateTenpaiCell(wait));
            }
        }

        var summary = new Label
        {
            Text = any ? "任意牌" : $"共听{kinds}种{total}张牌",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        summary.AddThemeFontSizeOverride("font_size", 18);
        summary.AddThemeColorOverride("font_color", TenpaiSummaryColor);
        _tenpaiBody.AddChild(summary);
    }

    private Control CreateTenpaiCell(TenpaiWait wait)
    {
        var cell = new Control { CustomMinimumSize = TenpaiCellSize, MouseFilter = MouseFilterEnum.Ignore };
        if (wait.Remaining == 0)
        {
            cell.Modulate = TenpaiGreyModulate;
        }

        var face = new TextureRect
        {
            Texture = _textures.GetTile(0, TileSpritePose.Standing, wait.Type),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        cell.AddChild(face);
        face.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        if (wait.IsJoker && _jokerMarkTex is not null)
        {
            // 2.5D 立牌贴图顶部约 20% 为绿色牌背与斜面，角标内移至白色牌面左上角。
            var joker = new TextureRect
            {
                Texture = _jokerMarkTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore,
                Position = new Vector2(MathF.Round(TenpaiCellSize.X * 0.04f), MathF.Round(TenpaiCellSize.Y * 0.20f)),
                Size = new Vector2(16, 16),
            };
            cell.AddChild(joker);
        }

        var badge = new Panel
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Position = new Vector2(TenpaiCellSize.X - 16, -6),
            Size = new Vector2(22, 22),
        };
        var badgeStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.78f, 0.12f, 0.12f, 1f),
            BorderColor = new Color(1f, 0.96f, 0.80f, 1f),
            CornerRadiusTopLeft = 11,
            CornerRadiusTopRight = 11,
            CornerRadiusBottomLeft = 11,
            CornerRadiusBottomRight = 11,
        };
        badgeStyle.SetBorderWidthAll(1);
        badge.AddThemeStyleboxOverride("panel", badgeStyle);
        var number = new Label
        {
            Text = wait.Remaining.ToString(),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        if (_numFont is not null)
        {
            number.AddThemeFontOverride("font", _numFont);
        }

        number.AddThemeFontSizeOverride("font_size", 16);
        badge.AddChild(number);
        number.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        cell.AddChild(badge);
        return cell;
    }

    private (Control Wrapper, Control HitTarget) CreateInteractiveSelfTile(HandTileView tile, bool selected, bool animate, bool wasSelected)
    {
        var wrapper = new Control
        {
            CustomMinimumSize = SelfHandTileSize,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Control inner = CreateTileNode(
            0,
            TileSpritePose.Standing,
            tile.Type,
            SelfHandTileSize,
            tile.IsJoker,
            showSelectedHighlight: false);
        inner.Size = SelfHandTileSize;
        wrapper.AddChild(inner);

        float targetY = selected ? SelectedLiftY : 0f;
        if (animate && selected != wasSelected)
        {
            float startY = wasSelected ? SelectedLiftY : 0f;
            inner.Position = new Vector2(0f, startY);
            Tween tween = inner.CreateTween();
            tween.TweenProperty(inner, "position:y", targetY, SelectedLiftSeconds)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
            inner.TreeExiting += tween.Kill;
        }
        else
        {
            inner.Position = new Vector2(0f, targetY);
        }

        return (wrapper, inner);
    }

    private Control CreateTileNode(
        byte relativeSeat,
        TileSpritePose pose,
        TileType type,
        Vector2 size,
        bool isJoker = false,
        bool showDiscardMarker = false,
        bool showWinningMarker = false,
        bool showHorseHighlight = false,
        bool showSelectedHighlight = false,
        bool showMatchHighlight = false)
    {
        var holder = new Control
        {
            CustomMinimumSize = size,
            MouseFilter = MouseFilterEnum.Ignore,
        };

        _ = showSelectedHighlight;

        if (showHorseHighlight && _highlightTex is not null)
        {
            var glow = new TextureRect
            {
                Texture = _highlightTex,
                Modulate = HorseHighlightColor,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            holder.AddChild(glow);
            glow.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            glow.OffsetLeft = -4;
            glow.OffsetTop = -4;
            glow.OffsetRight = 4;
            glow.OffsetBottom = 4;
        }

        var sprite = new TextureRect
        {
            Texture = _textures.GetTile(relativeSeat, pose, type),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        holder.AddChild(sprite);
        sprite.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        if (showMatchHighlight)
        {
            var blueOverlay = new ColorRect
            {
                Color = MatchHighlightColor,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            holder.AddChild(blueOverlay);
            blueOverlay.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        }

        if (isJoker && _jokerMarkTex is not null)
        {
            float markSize = MathF.Max(14f, MathF.Min(size.X, size.Y) * 0.42f);
            float offsetLeft = 1f;
            float offsetTop = 1f;
            float rotationDegrees = 0f;
            if (relativeSeat == 0 && pose == TileSpritePose.Standing)
            {
                // 己方 2.5D 立牌顶部约 20% 为绿色牌背与斜面，角标内移至白色牌面左上角。
                offsetLeft = MathF.Round(size.X * 0.04f);
                offsetTop = MathF.Round(size.Y * 0.20f);
            }
            else if (relativeSeat == 1 && pose == TileSpritePose.Flat)
            {
                // 右家倒牌逆时针旋转 90°，白色牌面位于顶部约 64%，角标旋转贴合左下角。
                rotationDegrees = -90f;
                offsetLeft = 2f;
                offsetTop = MathF.Max(1f, MathF.Round(size.Y * 0.64f) - markSize);
            }
            else if (relativeSeat == 3 && pose == TileSpritePose.Flat)
            {
                // 左家倒牌顺时针旋转 90°，角标旋转贴合白色牌面右上角。
                rotationDegrees = 90f;
                offsetLeft = MathF.Max(1f, size.X - markSize - 2f);
                offsetTop = 2f;
            }

            var joker = new TextureRect
            {
                Texture = _jokerMarkTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore,
                PivotOffset = new Vector2(markSize * 0.5f, markSize * 0.5f),
                RotationDegrees = rotationDegrees,
            };
            holder.AddChild(joker);
            joker.SetAnchorsPreset(LayoutPreset.TopLeft);
            joker.OffsetLeft = offsetLeft;
            joker.OffsetTop = offsetTop;
            joker.OffsetRight = offsetLeft + markSize;
            joker.OffsetBottom = offsetTop + markSize;
        }

        if (showWinningMarker && _winningMarkTex is not null)
        {
            float markSize = MathF.Max(14f, MathF.Min(size.X, size.Y) * 0.42f);
            float offsetLeft = MathF.Max(1f, size.X - markSize - 1f);
            float offsetTop = MathF.Max(1f, size.Y - markSize - 1f);
            float rotationDegrees = 0f;
            if (relativeSeat == 1 && pose == TileSpritePose.Flat)
            {
                // 右家倒牌逆时针旋转 90°，牌面右下角位于图片右上角。
                rotationDegrees = -90f;
                offsetLeft = MathF.Max(1f, size.X - markSize - 2f);
                offsetTop = 2f;
            }
            else if (relativeSeat == 3 && pose == TileSpritePose.Flat)
            {
                // 左家倒牌顺时针旋转 90°，白色牌面位于顶部约 64%，牌面右下角位于白面左下角。
                rotationDegrees = 90f;
                offsetLeft = 2f;
                offsetTop = MathF.Max(1f, MathF.Round(size.Y * 0.64f) - markSize);
            }
            else if ((relativeSeat == 0 || relativeSeat == 2) && pose == TileSpritePose.Flat)
            {
                // 己方与对家倒牌正立，白色牌面位于顶部约 76%，避开底部绿色 2.5D 底座。
                offsetLeft = MathF.Max(1f, size.X - markSize - 1f);
                offsetTop = MathF.Max(1f, MathF.Round(size.Y * 0.76f) - markSize);
            }

            var winMark = new TextureRect
            {
                Texture = _winningMarkTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore,
                PivotOffset = new Vector2(markSize * 0.5f, markSize * 0.5f),
                RotationDegrees = rotationDegrees,
            };
            holder.AddChild(winMark);
            winMark.SetAnchorsPreset(LayoutPreset.TopLeft);
            winMark.OffsetLeft = offsetLeft;
            winMark.OffsetTop = offsetTop;
            winMark.OffsetRight = offsetLeft + markSize;
            winMark.OffsetBottom = offsetTop + markSize;
        }

        if (showDiscardMarker && _discardMarkTex is not null)
        {
            var pin = new TextureRect
            {
                Texture = _discardMarkTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore,
                ZIndex = 2,
            };
            holder.AddChild(pin);
            pin.SetAnchorsPreset(LayoutPreset.CenterTop);
            pin.OffsetLeft = -10;
            pin.OffsetTop = -18;
            pin.OffsetRight = 10;
            pin.OffsetBottom = 4;

            float baseTop = pin.OffsetTop;
            float baseBottom = pin.OffsetBottom;
            Tween bounce = pin.CreateTween().SetLoops();
            bounce.TweenProperty(pin, "offset_top", baseTop - DiscardSignBouncePixels, DiscardSignHalfPeriodSeconds)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.InOut);
            bounce.Parallel().TweenProperty(pin, "offset_bottom", baseBottom - DiscardSignBouncePixels, DiscardSignHalfPeriodSeconds)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.InOut);
            bounce.TweenProperty(pin, "offset_top", baseTop, DiscardSignHalfPeriodSeconds)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.InOut);
            bounce.Parallel().TweenProperty(pin, "offset_bottom", baseBottom, DiscardSignHalfPeriodSeconds)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.InOut);
            pin.TreeExiting += bounce.Kill;
        }

        return holder;
    }

    private static bool HasTailDrawGap(IReadOnlyList<TileView> tiles, ushort? lastDrawnTileId) =>
        lastDrawnTileId is { } drawnId && tiles.Count >= 2 && tiles[^1].Id == drawnId;

    private static bool HasTailDrawGap(IReadOnlyList<HandTileView> tiles, ushort? lastDrawnTileId) =>
        lastDrawnTileId is { } drawnId && tiles.Count >= 2 && tiles[^1].Id == drawnId;

    private static Control CreateGapSpacer(bool vertical, int extent) =>
        vertical ? CreateVerticalSpacer(extent) : CreateHorizontalSpacer(extent);

    private static Control CreateHorizontalSpacer(int width) => new()
    {
        CustomMinimumSize = new Vector2(width, 1),
        MouseFilter = MouseFilterEnum.Ignore,
    };

    private static Control CreateVerticalSpacer(int height) => new()
    {
        CustomMinimumSize = new Vector2(1, height),
        MouseFilter = MouseFilterEnum.Ignore,
    };

    private static void ClearChildren(Node container)
    {
        foreach (Node child in container.GetChildren())
        {
            container.RemoveChild(child);
            child.QueueFree();
        }
    }

    private void OnSettingsButtonPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        SettingsPressed?.Invoke();
    }

    private void OnMenuButtonPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        MenuPressed?.Invoke();
    }

    private static bool Contains(IReadOnlyList<CommandVerb> verbs, CommandVerb verb)
    {
        for (int index = 0; index < verbs.Count; index++)
        {
            if (verbs[index] == verb)
            {
                return true;
            }
        }

        return false;
    }

    private void BuildJokerBadge()
    {
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.055f, 0.20f, 0.145f, 0.88f),
            BorderColor = new Color(0.86f, 0.72f, 0.34f, 0.85f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 9,
            CornerRadiusTopRight = 9,
            CornerRadiusBottomRight = 9,
            CornerRadiusBottomLeft = 9,
            ContentMarginLeft = 8,
            ContentMarginTop = 2,
            ContentMarginRight = 8,
            ContentMarginBottom = 2,
        };

        var panel = new PanelContainer
        {
            Name = "JokerBadge",
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = 4,
            Position = new Vector2(10, 4),
        };
        panel.AddThemeStyleboxOverride("panel", style);

        var row = new HBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        row.AddThemeConstantOverride("separation", 5);
        panel.AddChild(row);

        Control topBar = GetNode<Control>("SafeArea/BoardRoot/TopBar");
        topBar.AddChild(panel);
        _jokerBadge = panel;
        _jokerBadgeRow = row;
        UpdateJokerBadge(null, null);
    }

    private void UpdateJokerBadge(TileView? jokerTile, TileView? indicatorTile)
    {
        if (_jokerBadgeRow is null || _jokerBadge is null)
        {
            return;
        }

        if (_lastJokerBadgeTile == jokerTile && _lastJokerBadgeIndicator == indicatorTile && _jokerBadgeRow.GetChildCount() > 0)
        {
            return;
        }

        _lastJokerBadgeTile = jokerTile;
        _lastJokerBadgeIndicator = indicatorTile;
        ClearChildren(_jokerBadgeRow);

        var tileSize = new Vector2(24, 34);
        if (indicatorTile is { } ind)
        {
            AddBadgeLabel(_jokerBadgeRow, "翻", new Color(0.95f, 0.96f, 0.90f, 1f));
            _jokerBadgeRow.AddChild(CreateTileNode(0, TileSpritePose.Flat, ind.Type, tileSize, isJoker: false));
        }

        if (jokerTile is { } joker)
        {
            AddBadgeLabel(_jokerBadgeRow, "鬼", new Color(1.0f, 0.85f, 0.35f, 1f));
            _jokerBadgeRow.AddChild(CreateTileNode(0, TileSpritePose.Flat, joker.Type, tileSize, isJoker: true));
        }
        else
        {
            AddBadgeLabel(_jokerBadgeRow, "无鬼", new Color(0.84f, 0.92f, 0.88f, 1f));
        }

        UiFont.Apply(_jokerBadgeRow);
    }

    private static void AddBadgeLabel(HBoxContainer row, string text, Color color)
    {
        var label = new Label
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride("font_size", 15);
        label.AddThemeColorOverride("font_color", color);
        row.AddChild(label);
    }

    private static string FormatSigned(int value) => value >= 0 ? $"+{value}" : value.ToString();

    /// <summary>只比较渲染相关字段；任何视觉字段变化都触发重绘。</summary>
    private static bool SameContent(TableViewState? current, TableViewState next)
    {
        if (current is null)
        {
            return false;
        }

        if (current.RoundNo != next.RoundNo
            || current.TotalRounds != next.TotalRounds
            || current.JokerTile != next.JokerTile
            || current.JokerIndicatorTile != next.JokerIndicatorTile
            || current.ViewerSeat != next.ViewerSeat
            || current.WallCount != next.WallCount
            || current.SelectedTileId != next.SelectedTileId
            || current.Tenpai?.Signature != next.Tenpai?.Signature
            || current.LastDiscardTileId != next.LastDiscardTileId
            || !string.Equals(current.SpectatorModeLabel, next.SpectatorModeLabel, StringComparison.Ordinal)
            || current.Players.Count != next.Players.Count
            || current.Hand.Count != next.Hand.Count
            || !SameOptionalTiles(current.HorseTiles, next.HorseTiles)
            || !SameActions(current.EnabledActions, next.EnabledActions))
        {
            return false;
        }

        for (int index = 0; index < current.Players.Count; index++)
        {
            if (!SamePlayer(current.Players[index], next.Players[index]))
            {
                return false;
            }
        }

        for (int index = 0; index < current.Hand.Count; index++)
        {
            if (current.Hand[index] != next.Hand[index])
            {
                return false;
            }
        }

        return true;
    }

    private static bool SamePlayer(PlayerView current, PlayerView next) =>
        current.Seat == next.Seat
        && current.RelativeSeat == next.RelativeSeat
        && current.Name == next.Name
        && current.Score == next.Score
        && current.IsBanker == next.IsBanker
        && current.IsCurrent == next.IsCurrent
        && current.HandCount == next.HandCount
        && current.SeatState == next.SeatState
        && current.IsOnline == next.IsOnline
        && current.IsBot == next.IsBot
        && current.RoundContinueBadge == next.RoundContinueBadge
        && current.AvatarId == next.AvatarId
        && current.LastDrawnTileId == next.LastDrawnTileId
        && current.HasDrawnTile == next.HasDrawnTile
        && SameTiles(current.Melds, next.Melds)
        && SameMeldGroups(current.MeldGroups, next.MeldGroups)
        && SameTiles(current.Discards, next.Discards)
        && SameTiles(current.HandTiles, next.HandTiles)
        && SameTiles(current.RevealedTiles, next.RevealedTiles);

    private static bool SameMeldGroups(IReadOnlyList<MeldGroupView>? current, IReadOnlyList<MeldGroupView>? next)
    {
        if (ReferenceEquals(current, next))
        {
            return true;
        }

        if (current is null || next is null || current.Count != next.Count)
        {
            return false;
        }

        for (int index = 0; index < current.Count; index++)
        {
            if (current[index].Kind != next[index].Kind
                || current[index].TargetRelativeSeat != next[index].TargetRelativeSeat
                || !SameTiles(current[index].Tiles, next[index].Tiles))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameOptionalTiles(IReadOnlyList<TileView>? current, IReadOnlyList<TileView>? next)
    {
        if (ReferenceEquals(current, next))
        {
            return true;
        }

        if (current is null || next is null)
        {
            return false;
        }

        return SameTiles(current, next);
    }

    private static bool SameTiles(IReadOnlyList<TileView> current, IReadOnlyList<TileView> next)
    {
        if (current.Count != next.Count)
        {
            return false;
        }

        for (int index = 0; index < current.Count; index++)
        {
            if (current[index] != next[index])
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameActions(IReadOnlyList<CommandVerb> current, IReadOnlyList<CommandVerb> next)
    {
        if (current.Count != next.Count)
        {
            return false;
        }

        for (int index = 0; index < current.Count; index++)
        {
            if (current[index] != next[index])
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// 副露来源指向徽章：在碰（白色箭头）与明杠（暖金色箭头）上绘制半透明深黑圆底与正交实心箭头，
/// 指向目标玩家在当前视角下的屏幕方位（0 下、1 右、2 上、3 左）。
/// </summary>
internal sealed partial class MeldDirectionBadge : Control
{
    private static readonly Color BadgeBgColor = new(0.05f, 0.07f, 0.09f, 0.76f);
    private static readonly Color BadgeBorderColor = new(1f, 1f, 1f, 0.28f);
    private static readonly Color PongArrowColor = new(1f, 1f, 1f, 0.96f);
    private static readonly Color ExposedKongArrowColor = new(1f, 0.80f, 0.26f, 0.98f);

    private static readonly Vector2[] BaseArrowPoints =
    [
        new(0.62f, 0f),
        new(0.02f, -0.50f),
        new(0.02f, -0.21f),
        new(-0.56f, -0.21f),
        new(-0.56f, 0.21f),
        new(0.02f, 0.21f),
        new(0.02f, 0.50f),
    ];

    private byte _targetRelativeSeat;
    private bool _isExposedKong;

    public MeldDirectionBadge()
    {
        MouseFilter = MouseFilterEnum.Ignore;
    }

    public void Configure(byte targetRelativeSeat, bool isExposedKong, float diameter)
    {
        _targetRelativeSeat = targetRelativeSeat;
        _isExposedKong = isExposedKong;
        Vector2 size = new(diameter, diameter);
        CustomMinimumSize = size;
        Size = size;
        QueueRedraw();
    }

    public override void _Draw()
    {
        float diameter = MathF.Min(Size.X, Size.Y);
        if (diameter <= 0f)
        {
            return;
        }

        float radius = diameter * 0.5f;
        Vector2 center = Size * 0.5f;
        DrawCircle(center, radius, BadgeBgColor, antialiased: true);
        DrawArc(center, radius - 0.75f, 0f, Mathf.Tau, 24, BadgeBorderColor, 1.2f, antialiased: true);

        float angle = _targetRelativeSeat switch
        {
            0 => Mathf.Pi * 0.5f,
            1 => 0f,
            2 => -Mathf.Pi * 0.5f,
            _ => Mathf.Pi,
        };
        float cos = MathF.Cos(angle);
        float sin = MathF.Sin(angle);
        var points = new Vector2[BaseArrowPoints.Length];
        for (int index = 0; index < BaseArrowPoints.Length; index++)
        {
            Vector2 p = BaseArrowPoints[index] * radius;
            points[index] = center + new Vector2(
                p.X * cos - p.Y * sin,
                p.X * sin + p.Y * cos);
        }

        Color arrowColor = _isExposedKong ? ExposedKongArrowColor : PongArrowColor;
        DrawPolygon(points, [arrowColor]);
    }
}
