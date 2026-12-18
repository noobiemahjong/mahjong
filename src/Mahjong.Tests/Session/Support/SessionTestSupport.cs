using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Support;

namespace Mahjong.Tests.Session.Support;

/// <summary>
/// T-5 会话流程测试支撑：真实内容/查表只读单例、会话构造快捷方式、局面快照与带脚本的 tick 驱动器。
/// 不持有跨测试可变状态；驱动器一个实例对应一个会话，脚本必须是纯函数（同输入同输出）。
/// </summary>
public static class SessionTestSupport
{
    /// <summary>全景观察座位。</summary>
    public const byte FullViewSeat = 255;

    private static readonly Lazy<ContentCatalog> ContentHolder =
        new(() => ContentCatalog.Load(RepoPaths.ContentDirectory));

    /// <summary>仓库 <c>content/</c> 的只读内容视图；整个测试进程复用。</summary>
    public static ContentCatalog Content => ContentHolder.Value;

    /// <summary>当前内容的鬼牌牌种；无鬼为 <c>default(TileType)</c>。</summary>
    public static TileType Joker =>
        Content.Joker.Mode == JokerMode.FixedType && Content.Joker.Type.HasValue
            ? Content.Joker.Type.GetValueOrDefault()
            : default;

    /// <summary>用真实内容/查表创建四 Bot 会话（不启动）。</summary>
    public static GameSession CreateFourBots(TableCatalog tables, ulong seed, int tickRate = 10) =>
        LocalSessionFactory.CreateFourBots(Content, tables, seed, tickRate);

    /// <summary>用真实内容/查表创建单人会话（0 号真人、1–3 Bot；不启动）。</summary>
    public static GameSession CreateSinglePlayer(TableCatalog tables, ulong seed, int tickRate = 10) =>
        LocalSessionFactory.CreateSinglePlayer(Content, tables, seed, tickRate);

    /// <summary>按配置创建会话（不启动）。</summary>
    public static GameSession Create(SessionConfig config, TableCatalog tables, ulong seed) =>
        LocalSessionFactory.Create(config, Content, tables, seed);

    /// <summary>真实内容下的动作校验器，供测试脚本判断某一动作是否合法。</summary>
    public static CardAndSkillVerifier CreateVerifier(TableCatalog tables) =>
        new(new WinChecker(tables), Joker);

    /// <summary>局面状态哈希（64 字符小写 hex）。</summary>
    public static string Hash(GameSession session) => StateHash.Compute(session.State);

    /// <summary>牌数守恒检查：牌墙 + 公共揭示区 + 四家手牌 + 弃牌 + 副露牌 = 136（发牌后）。</summary>
    public static int CountTiles(GameState state)
    {
        int total = state.Wall.Count + state.Revealed.Count;
        foreach (PlayerState player in state.Players)
        {
            total += player.Hand.Count + player.Discards.Count;
            foreach (Meld meld in player.Melds)
            {
                total += meld.Tiles.Count;
            }
        }

        return total;
    }

    /// <summary>构造应答命令：Seq/ReceivedTick 不参与校验，统一填 0。</summary>
    public static GameCommand Command(byte seat, CommandVerb verb, long requestId, int slot = 0, ushort cardId = 0) =>
        new(0, 0, seat, verb, slot, cardId, requestId);

    /// <summary>手牌中第一张通过出牌校验的槽位；没有返回 -1。用于脚本化出牌。</summary>
    public static int FirstLegalDiscardSlot(GameSession session, CardAndSkillVerifier verifier, byte seat)
    {
        PlayerState player = session.State.Players[seat];
        IReadOnlyList<Tile> hand = player.Hand.Items;
        for (int slot = 0; slot < hand.Count; slot++)
        {
            if (verifier.Verify(session.State, player, skill: null, card: hand[slot], targetCard: null))
            {
                return slot;
            }
        }

        return -1;
    }
}
