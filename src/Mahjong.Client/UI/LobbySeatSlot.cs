using Godot;
using Mahjong.Client.View;

namespace Mahjong.Client.UI;

/// <summary>
/// 大厅四座槽位卡片（`SeatSlot0..3`）：展示座位号、玩家头像（`avatar01..18.png` + `ui_avatar_border.png`）、
/// 昵称底框（`ui_name_bg.png`）、房主徽章（`ui_blanker.png`）、准备勾（`ui_tick.png`）与「等待加入 / Bot 补位」状态。
/// </summary>
public partial class LobbySeatSlot : PanelContainer
{
    private static readonly string[] SeatWinds = ["东", "南", "西", "北"];
    private static readonly Color OccupiedStatusColor = new(0.106f, 0.478f, 0.345f, 1f);
    private static readonly Color SettlingStatusColor = new(0.82f, 0.48f, 0.08f, 1f);
    private static readonly Color EmptyStatusColor = new(0.357f, 0.510f, 0.451f, 1f);
    private static readonly Color EmptyModulate = new(0.75f, 0.80f, 0.78f, 0.58f);

    private static readonly Color NormalReadyBadgeColor = new(0.086f, 0.620f, 0.365f, 1f);
    private static readonly Color HostReadyBadgeColor = new(0.855f, 0.635f, 0.118f, 1f);

    private readonly TileTextureCatalog _textures = new();

    private Label _seatLabel = null!;
    private TextureRect _avatarIcon = null!;
    private TextureRect _hostBadge = null!;
    private PanelContainer _readyBadge = null!;
    private StyleBoxFlat _normalReadyBadgeStyle = null!;
    private StyleBoxFlat _hostReadyBadgeStyle = null!;
    private Label _nameLabel = null!;
    private Label _statusLabel = null!;

    public override void _Ready()
    {
        _seatLabel = GetNode<Label>("%SeatLabel");
        _avatarIcon = GetNode<TextureRect>("%AvatarIcon");
        _hostBadge = GetNode<TextureRect>("%HostBadge");
        _readyBadge = GetNode<PanelContainer>("%ReadyBadge");
        _normalReadyBadgeStyle = BuildReadyBadgeStyle(NormalReadyBadgeColor);
        _hostReadyBadgeStyle = BuildReadyBadgeStyle(HostReadyBadgeColor);
        _nameLabel = GetNode<Label>("%NameLabel");
        _statusLabel = GetNode<Label>("%StatusLabel");
    }

    private static StyleBoxFlat BuildReadyBadgeStyle(Color bgColor) => new()
    {
        ContentMarginLeft = 6f,
        ContentMarginTop = 6f,
        ContentMarginRight = 6f,
        ContentMarginBottom = 6f,
        BgColor = bgColor,
        BorderWidthLeft = 2,
        BorderWidthTop = 2,
        BorderWidthRight = 2,
        BorderWidthBottom = 2,
        BorderColor = Colors.White,
        CornerRadiusTopLeft = 16,
        CornerRadiusTopRight = 16,
        CornerRadiusBottomRight = 16,
        CornerRadiusBottomLeft = 16,
        ShadowColor = new Color(0f, 0f, 0f, 0.28f),
        ShadowSize = 3,
    };

    /// <summary>刷新槽位展示：已入座玩家显示头像、昵称、房主徽章与准备勾；空座显示 Bot 补位提示。</summary>
    public void UpdateSlot(
        int seatIndex,
        bool occupied,
        string displayName,
        ushort avatarId,
        bool isHost,
        bool isReady,
        bool isSelf,
        bool isSettling = false)
    {
        if (_seatLabel is null)
        {
            return;
        }

        string wind = seatIndex >= 0 && seatIndex < SeatWinds.Length ? SeatWinds[seatIndex] : "?";
        _seatLabel.Text = $"座位 {seatIndex + 1}（{wind}）";
        _hostBadge.Visible = isHost;
        bool showTick = occupied && !isSettling && (isHost || isReady);
        _readyBadge.Visible = showTick;
        if (showTick)
        {
            _readyBadge.AddThemeStyleboxOverride("panel", isHost ? _hostReadyBadgeStyle : _normalReadyBadgeStyle);
        }

        if (occupied)
        {
            _avatarIcon.Texture = _textures.GetAvatar(avatarId);
            _avatarIcon.Modulate = Colors.White;
            _nameLabel.Text = isSelf ? displayName + "（我）" : displayName;
            if (isSettling)
            {
                _statusLabel.Text = isHost ? "房主 · 结算中" : "结算中";
                _statusLabel.AddThemeColorOverride("font_color", SettlingStatusColor);
            }
            else
            {
                _statusLabel.Text = isHost ? "房主 · 等待开局" : (isReady ? "已准备" : "已入座");
                _statusLabel.AddThemeColorOverride("font_color", OccupiedStatusColor);
            }
        }
        else
        {
            _avatarIcon.Texture = _textures.GetAvatar((ushort)((seatIndex % 4) + 1));
            _avatarIcon.Modulate = EmptyModulate;
            _nameLabel.Text = "空位";
            _statusLabel.Text = "等待加入 / Bot 补位";
            _statusLabel.AddThemeColorOverride("font_color", EmptyStatusColor);
        }
    }
}
