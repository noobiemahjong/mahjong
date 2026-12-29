using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.View;
using Mahjong.Core.Content;

namespace Mahjong.Client.UI;

/// <summary>
/// 第 8 局终局大结算弹窗：清翠瓷玉外框 + 翡翠顶栏 + 4 张瓷白名次卡片
/// （第 1 名金色高亮与大赢家徽章），含名次、头像、昵称与 `num.ttf` 总分。
/// 单机显示「再来一局」与「返回主界面」；联机仅显示「返回主界面」。
/// </summary>
public partial class GameResultDialog : Control
{
    private const string AvatarBorderPath = "art/ui/ui_avatar_border.png";
    private const string RowWhiteTexPath = "art/ui_v2/row_white.png";
    private const string RowWinnerTexPath = "art/ui_v2/row_winner.png";

    private static readonly Color ScorePositiveColor = new(0.910f, 0.329f, 0.267f, 1f);
    private static readonly Color ScoreNegativeColor = new(0.106f, 0.478f, 0.345f, 1f);
    private static readonly Color NameColor = new(0.094f, 0.220f, 0.173f, 1f);
    private static readonly Color RankColor = new(0.298f, 0.478f, 0.412f, 1f);
    private static readonly Color FirstRankColor = new(0.702f, 0.506f, 0.063f, 1f);

    private readonly TileTextureCatalog _textures = new();

    private Label _summaryTitle = null!;
    private HBoxContainer _rankCards = null!;
    private Button _restartButton = null!;
    private Button _backButton = null!;

    private Texture2D? _avatarBorderTex;
    private Texture2D? _rowWhiteTex;
    private Texture2D? _rowWinnerTex;

    /// <summary>用户点击「再来一局」时触发（仅单机可见）。</summary>
    public event Action? RestartPressed;

    /// <summary>用户点击「返回主界面」时触发。</summary>
    public event Action? BackPressed;

    public override void _Ready()
    {
        UiFont.Apply(this);
        _summaryTitle = GetNode<Label>("%SummaryTitle");
        _rankCards = GetNode<HBoxContainer>("%RankCards");
        _restartButton = GetNode<Button>("%RestartButton");
        _backButton = GetNode<Button>("%BackButton");

        _avatarBorderTex = _textures.Get(AvatarBorderPath);
        _rowWhiteTex = _textures.Get(RowWhiteTexPath);
        _rowWinnerTex = _textures.Get(RowWinnerTexPath);

        _restartButton.Pressed += OnRestartClicked;
        _backButton.Pressed += OnBackClicked;
        Visible = false;
    }

    /// <summary>展示终局大结算快照。</summary>
    public void ShowResult(GameSettlementData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        _summaryTitle.Text = data.IsPositive ? "终局结算 · 满载而归" : "终局结算 · 再接再厉";

        foreach (Node child in _rankCards.GetChildren())
        {
            _rankCards.RemoveChild(child);
            child.QueueFree();
        }

        for (int index = 0; index < data.Rows.Count; index++)
        {
            _rankCards.AddChild(BuildRankCard(data.Rows[index]));
        }

        _restartButton.Text = data.RestartButtonText;
        _restartButton.Visible = data.ShowRestart;
        _backButton.Visible = data.ShowBack;
        Visible = true;
    }

    /// <summary>隐藏终局大结算弹窗。</summary>
    public void HideDialog()
    {
        Visible = false;
    }

    private void OnRestartClicked()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        RestartPressed?.Invoke();
    }

    private void OnBackClicked()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        BackPressed?.Invoke();
    }

    private Control BuildRankCard(GameSettlementRow row)
    {
        bool positive = row.TotalScore >= 0;
        bool isFirst = row.Rank == 1;
        var card = new PanelContainer
        {
            CustomMinimumSize = new Vector2(236, 308),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        Texture2D? cardTex = isFirst ? _rowWinnerTex : _rowWhiteTex;
        StyleBox cardStyle = cardTex is not null
            ? new StyleBoxTexture
            {
                Texture = cardTex,
                TextureMarginLeft = 14,
                TextureMarginRight = 14,
                TextureMarginTop = 14,
                TextureMarginBottom = 14,
                ContentMarginLeft = 18,
                ContentMarginRight = 18,
                ContentMarginTop = 20,
                ContentMarginBottom = 20,
            }
            : new StyleBoxFlat
            {
                BgColor = isFirst ? new Color(1.000f, 0.992f, 0.961f, 1f) : Colors.White,
                BorderColor = isFirst ? new Color(0.949f, 0.788f, 0.298f, 1f) : new Color(0.816f, 0.902f, 0.863f, 1f),
                BorderWidthLeft = isFirst ? 3 : 2,
                BorderWidthTop = isFirst ? 3 : 2,
                BorderWidthRight = isFirst ? 3 : 2,
                BorderWidthBottom = isFirst ? 3 : 2,
                CornerRadiusTopLeft = 14,
                CornerRadiusTopRight = 14,
                CornerRadiusBottomLeft = 14,
                CornerRadiusBottomRight = 14,
                ContentMarginLeft = 16,
                ContentMarginRight = 16,
                ContentMarginTop = 18,
                ContentMarginBottom = 18,
                ShadowColor = new Color(0.03f, 0.16f, 0.12f, isFirst ? 0.16f : 0.08f),
                ShadowSize = isFirst ? 10 : 4,
                ShadowOffset = new Vector2(0, 3),
            };
        card.AddThemeStyleboxOverride("panel", cardStyle);

        var content = new VBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        content.AddThemeConstantOverride("separation", 10);
        card.AddChild(content);

        if (isFirst)
        {
            var crownBadge = new PanelContainer
            {
                SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            };
            var crownStyle = new StyleBoxFlat
            {
                BgColor = new Color(0.949f, 0.788f, 0.298f, 1f),
                CornerRadiusTopLeft = 10,
                CornerRadiusTopRight = 10,
                CornerRadiusBottomLeft = 10,
                CornerRadiusBottomRight = 10,
                ContentMarginLeft = 12,
                ContentMarginRight = 12,
                ContentMarginTop = 2,
                ContentMarginBottom = 2,
            };
            crownBadge.AddThemeStyleboxOverride("panel", crownStyle);
            var crownLabel = new Label
            {
                Text = "👑 大赢家",
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            crownLabel.AddThemeFontSizeOverride("font_size", 15);
            crownLabel.AddThemeColorOverride("font_color", new Color(0.290f, 0.192f, 0.016f, 1f));
            crownBadge.AddChild(crownLabel);
            content.AddChild(crownBadge);
        }

        var rankLabel = new Label
        {
            Text = row.IsSelf ? $"第 {row.Rank} 名 · 你" : $"第 {row.Rank} 名",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        rankLabel.AddThemeFontSizeOverride("font_size", 20);
        rankLabel.AddThemeColorOverride("font_color", isFirst ? FirstRankColor : RankColor);
        content.AddChild(rankLabel);

        var avatarHost = new Control
        {
            CustomMinimumSize = new Vector2(92, 92),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
        };
        content.AddChild(avatarHost);

        var avatar = new TextureRect
        {
            Texture = _textures.GetAvatar(row.AvatarId),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Position = Vector2.Zero,
            Size = new Vector2(92, 92),
        };
        avatarHost.AddChild(avatar);

        if (_avatarBorderTex is not null)
        {
            var border = new TextureRect
            {
                Texture = _avatarBorderTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                Position = Vector2.Zero,
                Size = new Vector2(92, 92),
            };
            avatarHost.AddChild(border);
        }

        if (row.IsBot)
        {
            var botBadge = new BotBadgeIcon
            {
                Animate = true,
                Position = new Vector2(60f, -12f),
                Size = new Vector2(42f, 42f),
            };
            botBadge.Configure(_textures);
            avatarHost.AddChild(botBadge);
        }

        var nameLabel = new Label
        {
            Text = row.Name,
            HorizontalAlignment = HorizontalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        nameLabel.AddThemeFontSizeOverride("font_size", 20);
        nameLabel.AddThemeColorOverride("font_color", NameColor);
        content.AddChild(nameLabel);

        var scoreLabel = new Label
        {
            Text = row.TotalScore >= 0 ? $"+{row.TotalScore}" : row.TotalScore.ToString(),
            ThemeTypeVariation = "ScoreLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        scoreLabel.AddThemeFontSizeOverride("font_size", 42);
        scoreLabel.AddThemeColorOverride("font_color", positive ? ScorePositiveColor : ScoreNegativeColor);
        content.AddChild(scoreLabel);

        return card;
    }
}
