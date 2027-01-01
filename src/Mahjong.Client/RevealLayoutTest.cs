using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using Mahjong.Client.Input;
using Mahjong.Client.View;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;

namespace Mahjong.Client;

/// <summary>
/// 临时推牌布局预览场景：四家推牌态配合暗杠、明杠与碰，
/// 用于核查自家推牌尺寸与四家副露底边对齐效果。
/// </summary>
public partial class RevealLayoutTest : Control
{
    private Table _table = null!;
    private ClickRouter _router = new();
    private TableViewState _state = null!;

    public override void _Ready()
    {
        _table = GetNode<Table>("Table");
        _state = BuildRevealState();
        _table.Render(_state, _router, _ => { }, _ => { });
        _ = RelayoutAfterFramesAsync();
    }

    private async Task RelayoutAfterFramesAsync()
    {
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        _table.Render(_state, _router, _ => { }, _ => { });
    }

    private static TableViewState BuildRevealState()
    {
        TileType jokerType = new(31, SuitType.Dragon, 1); // 红中
        TileView jokerTile = new(0, "中", IsJoker: true, jokerType);

        ushort nextId = 1;

        TileType Char(byte rank) => new((ushort)(rank - 1), SuitType.Character, rank);
        TileType Dot(byte rank) => new((ushort)(8 + rank), SuitType.Dot, rank);
        TileType Bamboo(byte rank) => new((ushort)(17 + rank), SuitType.Bamboo, rank);
        TileType Wind(byte rank) => new((ushort)(26 + rank), SuitType.Wind, rank);

        TileView MakeTile(TileType type, bool isJoker = false, bool isWinning = false, bool isBack = false)
            => new(nextId++, type.Rank.ToString(), isJoker, type, isBack, isWinning);

        MeldGroupView MakeConcealedKong(TileType type)
        {
            var tiles = new TileView[4];
            for (int i = 0; i < 4; i++)
            {
                tiles[i] = MakeTile(type, isBack: i is 1 or 2);
            }

            return new MeldGroupView(MeldKind.KongConcealed, tiles, Meld.NoTargetSeat);
        }

        MeldGroupView MakeExposedKong(TileType type, byte targetRelativeSeat)
        {
            var tiles = new TileView[4];
            for (int i = 0; i < 4; i++)
            {
                tiles[i] = MakeTile(type);
            }

            return new MeldGroupView(MeldKind.KongExposed, tiles, targetRelativeSeat);
        }

        MeldGroupView MakePong(TileType type, byte targetRelativeSeat)
        {
            var tiles = new TileView[3];
            for (int i = 0; i < 3; i++)
            {
                tiles[i] = MakeTile(type);
            }

            return new MeldGroupView(MeldKind.Pong, tiles, targetRelativeSeat);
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

        TileView[] BuildDiscards(TileType[] types)
        {
            var discards = new TileView[types.Length];
            for (int i = 0; i < types.Length; i++)
            {
                discards[i] = MakeTile(types[i]);
            }

            return discards;
        }

        // Player0 (自家, Banker): 1 暗杠 + 10 张推牌（含红中鬼牌，最后一张胡牌）
        MeldGroupView[] melds0 = [MakeConcealedKong(Char(2))];
        TileView[] revealed0 =
        [
            MakeTile(jokerType, isJoker: true),
            MakeTile(Char(3)),
            MakeTile(Char(3)),
            MakeTile(Dot(3)),
            MakeTile(Dot(4)),
            MakeTile(Bamboo(2)),
            MakeTile(Bamboo(2)),
            MakeTile(Bamboo(3)),
            MakeTile(Wind(2)),
            MakeTile(Wind(2), isWinning: true),
        ];
        TileView[] discards0 = BuildDiscards([Wind(4), Wind(1), new(32, SuitType.Dragon, 2), Dot(5), Bamboo(1), Char(5), Char(1), Char(8)]);

        // Player1 (下家): 1 明杠 + 1 碰 + 7 张推牌
        MeldGroupView[] melds1 =
        [
            MakeExposedKong(Dot(2), targetRelativeSeat: 0),
            MakePong(Bamboo(4), targetRelativeSeat: 2),
        ];
        TileView[] revealed1 =
        [
            MakeTile(Char(2)),
            MakeTile(Char(4)),
            MakeTile(Char(5)),
            MakeTile(Char(6)),
            MakeTile(Char(7)),
            MakeTile(Dot(6)),
            MakeTile(Char(9)),
        ];
        TileView[] discards1 = BuildDiscards([jokerType, Wind(1), Bamboo(6), Dot(4), Char(3), Bamboo(3), Dot(7)]);

        // Player2 (对家): 1 碰 + 1 暗杠 + 7 张推牌
        MeldGroupView[] melds2 =
        [
            MakePong(Char(5), targetRelativeSeat: 3),
            MakeConcealedKong(Bamboo(1)),
        ];
        TileView[] revealed2 =
        [
            MakeTile(Bamboo(2)),
            MakeTile(Bamboo(3)),
            MakeTile(Bamboo(4)),
            MakeTile(Dot(7)),
            MakeTile(Dot(8)),
            MakeTile(Char(9)),
            MakeTile(Char(9)),
        ];
        TileView[] discards2 = BuildDiscards([Wind(1), Dot(2), Char(2), Bamboo(4), Char(4), Wind(4), Char(1)]);

        // Player3 (上家): 1 明杠 + 1 碰 + 7 张推牌
        MeldGroupView[] melds3 =
        [
            MakeExposedKong(Wind(3), targetRelativeSeat: 1),
            MakePong(Dot(6), targetRelativeSeat: 0),
        ];
        TileView[] revealed3 =
        [
            MakeTile(Char(1)),
            MakeTile(Dot(5)),
            MakeTile(Dot(7)),
            MakeTile(Char(5)),
            MakeTile(Char(7)),
            MakeTile(Bamboo(2)),
            MakeTile(Bamboo(3)),
        ];
        TileView[] discards3 = BuildDiscards([Char(6), Dot(3), Bamboo(5), Wind(2), Char(8), Dot(9)]);

        PlayerView[] players =
        [
            new(0, 0, "芋头", 29, true, true, 0, FlattenMelds(melds0), discards0, [], revealed0, SeatState.Online, true, 1, melds0, null, false, RoundContinueBadge.None, false),
            new(1, 1, "阿杰", -15, false, false, 0, FlattenMelds(melds1), discards1, [], revealed1, SeatState.Online, true, 2, melds1, null, false, RoundContinueBadge.None, true),
            new(2, 2, "思思", -1, false, false, 0, FlattenMelds(melds2), discards2, [], revealed2, SeatState.Online, true, 3, melds2, null, false, RoundContinueBadge.None, true),
            new(3, 3, "甜心兔", -13, false, false, 0, FlattenMelds(melds3), discards3, [], revealed3, SeatState.Online, true, 4, melds3, null, false, RoundContinueBadge.None, true),
        ];

        return new TableViewState(
            RoundNo: 3,
            ViewerSeat: 0,
            WallCount: 41,
            Players: players,
            Hand: [],
            SelectedTileId: null,
            EnabledActions: [],
            StatusLine: "推牌布局测试：检查自家推牌尺寸与四家副露底边对齐",
            HorseTiles: [],
            LastDiscardTileId: null,
            CountdownSeconds: 0,
            SpectatorModeLabel: null,
            Tenpai: null,
            TotalRounds: 8,
            JokerTile: jokerTile,
            JokerIndicatorTile: null);
    }
}
