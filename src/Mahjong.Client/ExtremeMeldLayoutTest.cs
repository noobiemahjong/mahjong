using System;
using System.Collections.Generic;
using Godot;
using Mahjong.Client.Input;
using Mahjong.Client.View;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;

namespace Mahjong.Client;

/// <summary>
/// 临时极限布局预览场景：四家全部 4 组暗杠 + 1 张主手牌 + 1 张摸牌，
/// 用于核查副露端锚点对齐与极限缩放表现。
/// </summary>
public partial class ExtremeMeldLayoutTest : Control
{
    private Table _table = null!;
    private ClickRouter _router = new();
    private TableViewState _state = null!;

    public override void _Ready()
    {
        _table = GetNode<Table>("Table");
        _state = BuildExtremeState();
        _table.Render(_state, _router, _ => { }, _ => { });
        _ = RelayoutAfterFramesAsync();
    }

    private async System.Threading.Tasks.Task RelayoutAfterFramesAsync()
    {
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        _table.Render(_state, _router, _ => { }, _ => { });
    }

    private static TableViewState BuildExtremeState()
    {
        TileType jokerType = new(31, SuitType.Dragon, 1); // 红中
        TileView jokerTile = new(0, "中", IsJoker: true, jokerType);

        ushort nextId = 1;
        MeldGroupView MakeConcealedKong(TileType type)
        {
            var tiles = new TileView[4];
            for (int i = 0; i < 4; i++)
            {
                bool isBack = i is 1 or 2;
                tiles[i] = new TileView(nextId++, type.Rank.ToString(), IsJoker: false, type, IsBack: isBack);
            }

            return new MeldGroupView(MeldKind.KongConcealed, tiles, Meld.NoTargetSeat);
        }

        IReadOnlyList<TileView> FlattenMelds(IReadOnlyList<MeldGroupView> groups)
        {
            var list = new List<TileView>(groups.Count * 4);
            foreach (MeldGroupView g in groups)
            {
                list.AddRange(g.Tiles);
            }

            return list;
        }

        TileType[] kongPool0 =
        [
            new(0, SuitType.Character, 1),
            new(1, SuitType.Character, 2),
            new(9, SuitType.Dot, 1),
            new(18, SuitType.Bamboo, 1),
        ];
        TileType[] kongPool1 =
        [
            new(2, SuitType.Character, 3),
            new(3, SuitType.Character, 4),
            new(10, SuitType.Dot, 2),
            new(19, SuitType.Bamboo, 2),
        ];
        TileType[] kongPool2 =
        [
            new(4, SuitType.Character, 5),
            new(5, SuitType.Character, 6),
            new(11, SuitType.Dot, 3),
            new(20, SuitType.Bamboo, 3),
        ];
        TileType[] kongPool3 =
        [
            new(6, SuitType.Character, 7),
            new(7, SuitType.Character, 8),
            new(12, SuitType.Dot, 4),
            new(21, SuitType.Bamboo, 4),
        ];

        TileType[][] pools = [kongPool0, kongPool1, kongPool2, kongPool3];
        string[] names = ["芋头", "电脑1", "电脑2", "电脑3"];
        bool[] bots = [false, true, true, true];

        var players = new PlayerView[4];
        for (byte seat = 0; seat < 4; seat++)
        {
            var groups = new MeldGroupView[4];
            for (int k = 0; k < 4; k++)
            {
                groups[k] = MakeConcealedKong(pools[seat][k]);
            }

            var discards = new TileView[4];
            for (int d = 0; d < 4; d++)
            {
                TileType dt = new((ushort)(27 + d), SuitType.Wind, (byte)(d + 1));
                discards[d] = new TileView(nextId++, dt.Rank.ToString(), IsJoker: false, dt);
            }

            players[seat] = new PlayerView(
                Seat: seat,
                RelativeSeat: seat,
                Name: names[seat],
                Score: 0,
                IsBanker: seat == 0,
                IsCurrent: seat == 0,
                HandCount: 2,
                Melds: FlattenMelds(groups),
                Discards: discards,
                HandTiles: Array.Empty<TileView>(),
                RevealedTiles: Array.Empty<TileView>(),
                SeatState: SeatState.Online,
                IsOnline: true,
                AvatarId: (ushort)(seat + 1),
                MeldGroups: groups,
                LastDrawnTileId: seat == 0 ? (ushort)202 : null,
                HasDrawnTile: true,
                RoundContinueBadge: RoundContinueBadge.None,
                IsBot: bots[seat]);
        }

        HandTileView[] selfHand =
        [
            new(201, "5W", IsJoker: false, HandSlot: 0, Type: new TileType(4, SuitType.Character, 5)),
            new(202, "4B", IsJoker: false, HandSlot: 1, Type: new TileType(12, SuitType.Dot, 4)),
        ];

        return new TableViewState(
            RoundNo: 1,
            ViewerSeat: 0,
            WallCount: 12,
            Players: players,
            Hand: selfHand,
            SelectedTileId: null,
            EnabledActions: Array.Empty<CommandVerb>(),
            StatusLine: "极限布局测试：四家 4 暗杠 + 1 手牌 + 1 摸牌",
            HorseTiles: Array.Empty<TileView>(),
            LastDiscardTileId: null,
            CountdownSeconds: 30,
            SpectatorModeLabel: null,
            Tenpai: null,
            TotalRounds: 8,
            JokerTile: jokerTile,
            JokerIndicatorTile: null);
    }
}
