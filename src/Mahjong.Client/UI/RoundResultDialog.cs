using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Settings;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;

namespace Mahjong.Client.UI;

/// <summary>
/// 单局结算弹窗：清翠瓷玉卡片 + 胜/负/流局主题顶栏 + 4 行相对座位明细
/// （头像/庄标/昵称、行内行为胶囊标签、副露+摊牌手牌+间距+胡牌张、num.ttf 分差+胡标）
/// + 底部翻马条 + 「继续」主按钮与联机倒计时。纯表现层，不引用 Session。
/// </summary>
public partial class RoundResultDialog : Control
{
    private const string BankerMarkPath = "art/ui/ui_game_over_banker.png";
    private const string HeaderWinTexPath = "art/ui_v2/header_win_filigree.png";
    private const string HeaderLoseTexPath = "art/ui_v2/header_emerald_filigree.png";
    private const string HeaderDrawTexPath = "art/ui_v2/header_draw_filigree.png";
    private const string RowWhiteTexPath = "art/ui_v2/row_white.png";
    private const string RowWinnerTexPath = "art/ui_v2/row_winner.png";
    private const string RibbonHuTexPath = "art/ui_v2/ribbon_hu.png";

    private const float AvatarCardWidth = 84f;
    private const float AvatarCardHeight = 86f;
    private const int AvatarCardCornerRadius = 11;
    private const float BaseTileWidth = 38f;
    private const float BaseTileHeight = 59f;
    private const float MaxTilesRowWidth = 710f;
    private const float HorseTileWidth = 36f;
    private const float HorseTileHeight = 56f;

    private static readonly Color HeaderWinBg = new(0.910f, 0.329f, 0.267f, 1f);
    private static readonly Color HeaderLoseBg = new(0.067f, 0.420f, 0.294f, 1f);
    private static readonly Color HeaderDrawBg = new(0.353f, 0.431f, 0.400f, 1f);
    private static readonly Color HeaderBorderGold = new(0.949f, 0.788f, 0.298f, 0.92f);
    private static readonly Color RowBgNormal = Colors.White;
    private static readonly Color RowBgWinner = new(1.000f, 0.992f, 0.961f, 1f);
    private static readonly Color RowBorderColor = new(0.863f, 0.925f, 0.894f, 1f);
    private static readonly Color RowWinnerBorder = new(0.949f, 0.788f, 0.298f, 1f);
    private static readonly Color AvatarBorderGold = new(0.86f, 0.76f, 0.45f, 0.90f);
    private static readonly Color AvatarNameColor = new(0.96f, 0.97f, 0.94f, 1f);
    private static readonly Color AvatarNameOutlineColor = new(0.03f, 0.08f, 0.06f, 0.95f);
    private static readonly Color ScorePositiveColor = new(0.910f, 0.329f, 0.267f, 1f);
    private static readonly Color ScoreNegativeColor = new(0.106f, 0.478f, 0.345f, 1f);
    private static readonly Color ScoreZeroColor = new(0.357f, 0.510f, 0.451f, 1f);
    private static readonly Color NameTextColor = new(0.094f, 0.220f, 0.173f, 1f);
    private static readonly Color HorseHighlightBg = new(1.000f, 0.961f, 0.835f, 1f);
    private static readonly Color HorseHighlightBorder = new(0.949f, 0.788f, 0.298f, 1f);
    private static readonly Color HorseNormalBorder = new(0.800f, 0.880f, 0.845f, 0.9f);

    private readonly TileTextureCatalog _textures = new();

    private PanelContainer _headerBar = null!;
    private Label _bannerTitle = null!;
    private Label _roundBadge = null!;
    private VBoxContainer _playerRows = null!;
    private Control _horseSummary = null!;
    private HBoxContainer _horseTiles = null!;
    private Button _continueButton = null!;
    private Label _countdownLabel = null!;

    private GradientTexture2D? _avatarNameScrimTex;
    private Texture2D? _bankerMarkTex;
    private Texture2D? _jokerMarkTex;
    private Texture2D? _winningMarkTex;
    private Texture2D? _headerWinTex;
    private Texture2D? _headerLoseTex;
    private Texture2D? _headerDrawTex;
    private Texture2D? _rowWhiteTex;
    private Texture2D? _rowWinnerTex;
    private Texture2D? _ribbonHuTex;

    /// <summary>用户点击「继续」按钮时触发。</summary>
    public event Action? ContinuePressed;

    public override void _Ready()
    {
        UiFont.Apply(this);
        _headerBar = GetNode<PanelContainer>("%HeaderBar");
        _bannerTitle = GetNode<Label>("%BannerTitle");
        _roundBadge = GetNode<Label>("%RoundBadge");
        _playerRows = GetNode<VBoxContainer>("%PlayerRows");
        _horseSummary = GetNode<Control>("%HorseSummary");
        _horseTiles = GetNode<HBoxContainer>("%HorseTiles");
        _continueButton = GetNode<Button>("%ContinueButton");
        _countdownLabel = GetNode<Label>("%CountdownLabel");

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
        _bankerMarkTex = _textures.Get(BankerMarkPath);
        _jokerMarkTex = _textures.GetMark("joker");
        _winningMarkTex = _textures.GetMark("winning");
        _headerWinTex = _textures.Get(HeaderWinTexPath);
        _headerLoseTex = _textures.Get(HeaderLoseTexPath);
        _headerDrawTex = _textures.Get(HeaderDrawTexPath);
        _rowWhiteTex = _textures.Get(RowWhiteTexPath);
        _rowWinnerTex = _textures.Get(RowWinnerTexPath);
        _ribbonHuTex = _textures.Get(RibbonHuTexPath);

        _continueButton.Pressed += OnContinueClicked;
        Visible = false;
    }

    /// <summary>展示单局结算快照。</summary>
    public void ShowResult(RoundSettlementData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        (string titleText, Color headerBg, Texture2D? headerTex) = data.BannerKind switch
        {
            RoundResultBannerKind.Win => ("自 摸 胡 牌", HeaderWinBg, _headerWinTex),
            RoundResultBannerKind.Lose => ("他 家 胡 牌", HeaderLoseBg, _headerLoseTex),
            _ => ("本 局 流 局", HeaderDrawBg, _headerDrawTex),
        };
        _bannerTitle.Text = titleText;
        StyleBox headerStyle = headerTex is not null
            ? new StyleBoxTexture
            {
                Texture = headerTex,
                TextureMarginLeft = 68,
                TextureMarginRight = 68,
                TextureMarginTop = 22,
                TextureMarginBottom = 22,
                ContentMarginLeft = 28,
                ContentMarginRight = 28,
                ContentMarginTop = 10,
                ContentMarginBottom = 14,
            }
            : new StyleBoxFlat
            {
                BgColor = headerBg,
                BorderColor = HeaderBorderGold,
                BorderWidthBottom = 3,
                CornerRadiusTopLeft = 16,
                CornerRadiusTopRight = 16,
                ContentMarginLeft = 20,
                ContentMarginRight = 20,
                ContentMarginTop = 10,
                ContentMarginBottom = 10,
            };
        _headerBar.AddThemeStyleboxOverride("panel", headerStyle);
        _textures.SetSkin(ClientSettings.Current.TileSkin);
        _roundBadge.Text = $"第 {data.RoundNo} 局";

        ClearChildren(_playerRows);
        for (int index = 0; index < data.Rows.Count; index++)
        {
            _playerRows.AddChild(BuildPlayerRow(data.Rows[index]));
        }

        PopulateHorses(data.Horses);

        if (data.IsFinalRound)
        {
            _continueButton.Visible = true;
            _continueButton.Disabled = false;
            _continueButton.Text = "查看总结算";
            UpdateCountdown(-1);
        }
        else if (data.IsSpectator)
        {
            _continueButton.Visible = true;
            _continueButton.Disabled = false;
            _continueButton.Text = "关闭";
            UpdateCountdown(data.CountdownSeconds);
        }
        else
        {
            _continueButton.Visible = true;
            _continueButton.Disabled = false;
            _continueButton.Text = "继续";
            UpdateCountdown(data.CountdownSeconds);
        }

        Visible = true;
    }

    /// <summary>联机提交「继续」后切为等待态。</summary>
    public void SetWaitingForOthers()
    {
        _continueButton.Disabled = true;
        _continueButton.Text = "已准备，等待其他玩家";
    }

    /// <summary>刷新底部倒计时显示；负数隐藏。</summary>
    public void UpdateCountdown(int seconds)
    {
        if (seconds < 0)
        {
            _countdownLabel.Visible = false;
            _countdownLabel.Text = string.Empty;
            return;
        }

        _countdownLabel.Visible = true;
        _countdownLabel.Text = seconds.ToString();
    }

    /// <summary>隐藏单局结算弹窗。</summary>
    public void HideDialog()
    {
        Visible = false;
    }

    private void OnContinueClicked()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        ContinuePressed?.Invoke();
    }

    private Control BuildPlayerRow(RoundSettlementRow row)
    {
        var panel = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 102),
        };
        Texture2D? rowTex = row.IsWinner ? _rowWinnerTex : _rowWhiteTex;
        StyleBox rowStyle = rowTex is not null
            ? new StyleBoxTexture
            {
                Texture = rowTex,
                TextureMarginLeft = 14,
                TextureMarginRight = 14,
                TextureMarginTop = 14,
                TextureMarginBottom = 14,
                ContentMarginLeft = 14,
                ContentMarginRight = 14,
                ContentMarginTop = 9,
                ContentMarginBottom = 9,
            }
            : MakeBox(
                row.IsWinner ? RowBgWinner : RowBgNormal,
                row.IsWinner ? RowWinnerBorder : RowBorderColor,
                row.IsWinner ? 2 : 1,
                10,
                8,
                9);
        panel.AddThemeStyleboxOverride("panel", rowStyle);

        var root = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        root.AddThemeConstantOverride("separation", 10);
        panel.AddChild(root);

        root.AddChild(BuildAvatarColumn(row));
        root.AddChild(BuildCenterColumn(row));
        root.AddChild(BuildScoreColumn(row));
        return panel;
    }

    private Control BuildAvatarColumn(RoundSettlementRow row)
    {
        var wrapper = new Control
        {
            CustomMinimumSize = new Vector2(96f, AvatarCardHeight),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };

        var card = new Control
        {
            Position = new Vector2(6f, 0f),
            Size = new Vector2(AvatarCardWidth, AvatarCardHeight),
        };
        wrapper.AddChild(card);

        var dropShadow = new Panel
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Position = Vector2.Zero,
            Size = new Vector2(AvatarCardWidth, AvatarCardHeight),
        };
        dropShadow.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0f, 0f, 0f, 0.18f),
            CornerRadiusTopLeft = AvatarCardCornerRadius,
            CornerRadiusTopRight = AvatarCardCornerRadius,
            CornerRadiusBottomLeft = AvatarCardCornerRadius,
            CornerRadiusBottomRight = AvatarCardCornerRadius,
            ShadowColor = new Color(0f, 0f, 0f, 0.28f),
            ShadowSize = 3,
            ShadowOffset = new Vector2(0f, 2f),
        });
        card.AddChild(dropShadow);

        var clipPanel = new Panel
        {
            ClipChildren = CanvasItem.ClipChildrenMode.AndDraw,
            MouseFilter = MouseFilterEnum.Ignore,
            Position = Vector2.Zero,
            Size = new Vector2(AvatarCardWidth, AvatarCardHeight),
        };
        clipPanel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.95f, 0.91f, 0.82f, 1.0f),
            CornerRadiusTopLeft = AvatarCardCornerRadius,
            CornerRadiusTopRight = AvatarCardCornerRadius,
            CornerRadiusBottomLeft = AvatarCardCornerRadius,
            CornerRadiusBottomRight = AvatarCardCornerRadius,
        });
        card.AddChild(clipPanel);

        var avatar = new TextureRect
        {
            Texture = _textures.GetAvatar(row.AvatarId),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        clipPanel.AddChild(avatar);
        avatar.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        avatar.OffsetTop = -4f;
        avatar.OffsetBottom = -4f;

        if (_avatarNameScrimTex is not null)
        {
            var scrim = new TextureRect
            {
                Texture = _avatarNameScrimTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            clipPanel.AddChild(scrim);
            scrim.AnchorLeft = 0f;
            scrim.AnchorRight = 1f;
            scrim.AnchorTop = 0.64f;
            scrim.AnchorBottom = 1f;
        }

        var nameLabel = new Label
        {
            Text = row.Name,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        nameLabel.AddThemeFontSizeOverride("font_size", 13);
        nameLabel.AddThemeColorOverride("font_color", AvatarNameColor);
        nameLabel.AddThemeColorOverride("font_outline_color", AvatarNameOutlineColor);
        nameLabel.AddThemeConstantOverride("outline_size", 2);
        clipPanel.AddChild(nameLabel);
        nameLabel.AnchorLeft = 0f;
        nameLabel.AnchorRight = 1f;
        nameLabel.AnchorTop = 0.73f;
        nameLabel.AnchorBottom = 0.97f;
        nameLabel.OffsetLeft = 4f;
        nameLabel.OffsetRight = -4f;

        var border = new Panel
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Position = Vector2.Zero,
            Size = new Vector2(AvatarCardWidth, AvatarCardHeight),
        };
        border.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            DrawCenter = false,
            BorderColor = row.IsWinner ? RowWinnerBorder : AvatarBorderGold,
            BorderWidthLeft = 2,
            BorderWidthTop = 2,
            BorderWidthRight = 2,
            BorderWidthBottom = 2,
            CornerRadiusTopLeft = AvatarCardCornerRadius,
            CornerRadiusTopRight = AvatarCardCornerRadius,
            CornerRadiusBottomLeft = AvatarCardCornerRadius,
            CornerRadiusBottomRight = AvatarCardCornerRadius,
        });
        card.AddChild(border);

        if (row.IsBanker && _bankerMarkTex is not null)
        {
            var banker = new TextureRect
            {
                Texture = _bankerMarkTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore,
                Position = new Vector2(-6f, -6f),
                Size = new Vector2(26f, 26f),
            };
            card.AddChild(banker);
        }

        if (row.IsBot)
        {
            var botBadge = new BotBadgeIcon
            {
                Animate = true,
                Position = new Vector2(AvatarCardWidth - 28f + 6f, -8f),
                Size = new Vector2(28f, 28f),
            };
            botBadge.Configure(_textures);
            card.AddChild(botBadge);
        }

        return wrapper;
    }

    private Control BuildCenterColumn(RoundSettlementRow row)
    {
        var column = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        column.AddThemeConstantOverride("separation", 4);

        if (row.ActionTags.Count > 0)
        {
            var tagsRow = new HBoxContainer();
            tagsRow.AddThemeConstantOverride("separation", 6);
            for (int index = 0; index < row.ActionTags.Count; index++)
            {
                tagsRow.AddChild(BuildActionTagChip(row.ActionTags[index]));
            }

            column.AddChild(tagsRow);
        }

        column.AddChild(BuildTilesRow(row));
        return column;
    }

    private Control BuildActionTagChip(SettlementActionTag tag)
    {
        (Color bg, Color border, Color text) = tag.Tone switch
        {
            SettlementTagTone.Win => (new Color(1.000f, 0.910f, 0.898f, 1f), new Color(0.961f, 0.718f, 0.686f, 1f), new Color(0.788f, 0.239f, 0.184f, 1f)),
            SettlementTagTone.Kong => (new Color(0.890f, 0.961f, 0.933f, 1f), new Color(0.639f, 0.863f, 0.776f, 1f), new Color(0.067f, 0.420f, 0.294f, 1f)),
            SettlementTagTone.Penalty => (new Color(0.988f, 0.910f, 0.918f, 1f), new Color(0.894f, 0.569f, 0.592f, 1f), new Color(0.659f, 0.141f, 0.188f, 1f)),
            _ => (new Color(1.000f, 0.957f, 0.824f, 1f), new Color(0.949f, 0.824f, 0.478f, 1f), new Color(0.604f, 0.420f, 0.000f, 1f)),
        };

        var chip = new PanelContainer();
        chip.AddThemeStyleboxOverride("panel", MakeBox(bg, border, 1, 9, 9, 2));

        var label = new Label
        {
            Text = tag.Text,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.AddThemeFontSizeOverride("font_size", 13);
        label.AddThemeColorOverride("font_color", text);
        chip.AddChild(label);
        return chip;
    }

    private Control BuildTilesRow(RoundSettlementRow row)
    {
        var tilesRow = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Begin,
        };
        tilesRow.AddThemeConstantOverride("separation", 0);

        int tileCount = row.HandTiles.Count + (row.WinningTile.HasValue ? 1 : 0);
        int meldGroups = row.MeldGroups.Count;
        for (int index = 0; index < meldGroups; index++)
        {
            tileCount += row.MeldGroups[index].Tiles.Count;
        }

        float extraGap = 0f;
        if (meldGroups > 0)
        {
            extraGap += (meldGroups - 1) * 8f;
            if (row.HandTiles.Count > 0 || row.WinningTile.HasValue)
            {
                extraGap += 12f;
            }
        }

        if (row.WinningTile.HasValue)
        {
            extraGap += 18f;
        }

        float tileWidth = BaseTileWidth;
        if (tileCount > 0)
        {
            float required = tileCount * BaseTileWidth + extraGap;
            if (required > MaxTilesRowWidth)
            {
                tileWidth = Math.Max(28f, (MaxTilesRowWidth - extraGap) / tileCount);
            }
        }

        float tileHeight = Mathf.Round(tileWidth * (BaseTileHeight / BaseTileWidth));

        for (int groupIndex = 0; groupIndex < meldGroups; groupIndex++)
        {
            if (groupIndex > 0)
            {
                tilesRow.AddChild(CreateSpacer(8f));
            }

            IReadOnlyList<TileView> meldTiles = row.MeldGroups[groupIndex].Tiles;
            for (int tileIndex = 0; tileIndex < meldTiles.Count; tileIndex++)
            {
                tilesRow.AddChild(CreateTileNode(meldTiles[tileIndex], tileWidth, tileHeight, isWinning: false));
            }
        }

        if (meldGroups > 0 && (row.HandTiles.Count > 0 || row.WinningTile.HasValue))
        {
            tilesRow.AddChild(CreateSpacer(12f));
        }

        for (int index = 0; index < row.HandTiles.Count; index++)
        {
            tilesRow.AddChild(CreateTileNode(row.HandTiles[index], tileWidth, tileHeight, isWinning: false));
        }

        if (row.WinningTile is { } winningTile)
        {
            tilesRow.AddChild(CreateSpacer(18f));
            tilesRow.AddChild(CreateTileNode(winningTile, tileWidth, tileHeight, isWinning: true));
        }

        return tilesRow;
    }

    private Control CreateTileNode(TileView tile, float width, float height, bool isWinning)
    {
        var holder = new Control
        {
            CustomMinimumSize = new Vector2(width, height),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };

        TileSpritePose pose = tile.IsBack ? TileSpritePose.BackFlat : TileSpritePose.Flat;
        Texture2D? texture = tile.Type.Id != TileType.UnknownId && tile.Type.Suit != 0
            ? _textures.GetTile(0, pose, tile.Type)
            : null;
        if (texture is not null)
        {
            var rect = new TextureRect
            {
                Texture = texture,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                Position = Vector2.Zero,
                Size = new Vector2(width, height),
            };
            holder.AddChild(rect);
        }
        else
        {
            var fallback = new PanelContainer
            {
                Position = Vector2.Zero,
                Size = new Vector2(width, height),
            };
            fallback.AddThemeStyleboxOverride("panel", MakeBox(new Color(0.95f, 0.94f, 0.90f, 1f), new Color(0.6f, 0.55f, 0.45f, 1f), 1, 4, 2, 2));
            var text = new Label
            {
                Text = tile.IsBack ? "背" : tile.Label,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            text.AddThemeFontSizeOverride("font_size", 11);
            text.AddThemeColorOverride("font_color", NameTextColor);
            fallback.AddChild(text);
            holder.AddChild(fallback);
        }

        if (!tile.IsBack && tile.IsJoker && _jokerMarkTex is not null)
        {
            float markSize = Mathf.Round(width * 0.46f);
            var jokerMark = new TextureRect
            {
                Texture = _jokerMarkTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                Position = new Vector2(1f, 1f),
                Size = new Vector2(markSize, markSize),
            };
            holder.AddChild(jokerMark);
        }

        if (isWinning && _winningMarkTex is not null)
        {
            float markW = Mathf.Round(width * 0.48f);
            float markH = Mathf.Round(markW * 0.88f);
            float faceBottom = Mathf.Round(height * 0.78f);
            var winMark = new TextureRect
            {
                Texture = _winningMarkTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                Position = new Vector2(width - markW - 1f, faceBottom - markH),
                Size = new Vector2(markW, markH),
            };
            holder.AddChild(winMark);
        }

        return holder;
    }

    private Control BuildScoreColumn(RoundSettlementRow row)
    {
        var box = new HBoxContainer
        {
            CustomMinimumSize = new Vector2(142, 0),
            Alignment = BoxContainer.AlignmentMode.End,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        box.AddThemeConstantOverride("separation", 10);

        var scoreLabel = new Label
        {
            Text = row.ScoreDelta > 0 ? $"+{row.ScoreDelta}" : (row.ScoreDelta == 0 ? "+0" : row.ScoreDelta.ToString()),
            ThemeTypeVariation = "ScoreLabel",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            CustomMinimumSize = new Vector2(72, 0),
        };
        scoreLabel.AddThemeFontSizeOverride("font_size", 32);
        scoreLabel.AddThemeColorOverride(
            "font_color",
            row.ScoreDelta > 0 ? ScorePositiveColor : (row.ScoreDelta < 0 ? ScoreNegativeColor : ScoreZeroColor));
        box.AddChild(scoreLabel);

        var huSlot = new Control
        {
            CustomMinimumSize = new Vector2(68, 44),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        if (row.IsWinner)
        {
            var badge = new PanelContainer
            {
                Position = Vector2.Zero,
                Size = new Vector2(68, 44),
            };
            StyleBox badgeStyle = _ribbonHuTex is not null
                ? new StyleBoxTexture
                {
                    Texture = _ribbonHuTex,
                    ContentMarginLeft = 6,
                    ContentMarginRight = 6,
                    ContentMarginTop = 2,
                    ContentMarginBottom = 4,
                }
                : MakeBox(new Color(0.910f, 0.329f, 0.267f, 1f), new Color(0.949f, 0.788f, 0.298f, 1f), 2, 10, 2, 2);
            badge.AddThemeStyleboxOverride("panel", badgeStyle);
            var huLabel = new Label
            {
                Text = "胡",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            huLabel.AddThemeFontSizeOverride("font_size", 24);
            huLabel.AddThemeColorOverride("font_color", new Color(1f, 0.96f, 0.80f, 1f));
            badge.AddChild(huLabel);
            huSlot.AddChild(badge);
        }

        box.AddChild(huSlot);
        return box;
    }

    private void PopulateHorses(IReadOnlyList<TileView> horses)
    {
        ClearChildren(_horseTiles);
        if (horses.Count == 0)
        {
            _horseSummary.Visible = false;
            return;
        }

        _horseSummary.Visible = true;
        for (int index = 0; index < horses.Count; index++)
        {
            TileView horse = horses[index];
            var frame = new PanelContainer();
            frame.AddThemeStyleboxOverride(
                "panel",
                horse.IsWinning
                    ? MakeBox(HorseHighlightBg, HorseHighlightBorder, 2, 6, 3, 3)
                    : MakeBox(new Color(0.945f, 0.969f, 0.957f, 0.9f), HorseNormalBorder, 1, 6, 3, 3));
            frame.AddChild(CreateTileNode(horse, HorseTileWidth, HorseTileHeight, isWinning: false));
            _horseTiles.AddChild(frame);
        }
    }

    private static Control CreateSpacer(float width) => new()
    {
        CustomMinimumSize = new Vector2(width, 1),
    };

    private static void ClearChildren(Node parent)
    {
        foreach (Node child in parent.GetChildren())
        {
            parent.RemoveChild(child);
            child.QueueFree();
        }
    }

    private static StyleBoxFlat MakeBox(Color bg, Color border, int borderWidth, int radius, int padX, int padY) => new()
    {
        BgColor = bg,
        BorderColor = border,
        BorderWidthLeft = borderWidth,
        BorderWidthTop = borderWidth,
        BorderWidthRight = borderWidth,
        BorderWidthBottom = borderWidth,
        CornerRadiusTopLeft = radius,
        CornerRadiusTopRight = radius,
        CornerRadiusBottomLeft = radius,
        CornerRadiusBottomRight = radius,
        ContentMarginLeft = padX,
        ContentMarginRight = padX,
        ContentMarginTop = padY,
        ContentMarginBottom = padY,
    };
}
