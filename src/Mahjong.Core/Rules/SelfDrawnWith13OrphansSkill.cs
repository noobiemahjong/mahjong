namespace Mahjong.Core.Rules;

/// <summary>
/// 十三幺自摸：手牌恰好 14 张，剔除鬼牌后仅含幺九牌（1/9 万筒条、风、箭）、任一幺九至多 2 张且至多 1 对，副露不参与判定。
/// 十三幺优先于七对与普通自摸：同一手牌只允许 <see cref="SelfDrawnWith13OrphansSkill"/> 命中。
/// </summary>
public sealed class SelfDrawnWith13OrphansSkill : Skill
{
    private readonly IWinChecker _wins;

    /// <summary>创建十三幺自摸技能。</summary>
    /// <param name="wins">胡牌判定器；判定期只读。</param>
    /// <param name="joker">当前局鬼牌牌种；<c>default(TileType)</c> 表示本局无鬼。</param>
    /// <exception cref="ArgumentNullException"><paramref name="wins"/> 为 null。</exception>
    public SelfDrawnWith13OrphansSkill(IWinChecker wins, TileType joker = default)
        : base(joker)
    {
        ArgumentNullException.ThrowIfNull(wins);
        _wins = wins;
    }

    /// <inheritdoc />
    public override SkillId Id => SkillId.SelfDrawnWith13Orphans;

    /// <summary>
    /// 前置条件：<see cref="IWinChecker.IsThirteenOrphans"/> 为 true。本方法不改局面。
    /// </summary>
    /// <inheritdoc />
    public override bool Validate(SkillContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return _wins.IsThirteenOrphans(context.Source.Hand.Items, Joker);
    }

    /// <summary>
    /// 只复校验，不改局面：分数与局结束的结算归流程层。
    /// </summary>
    /// <inheritdoc />
    public override void Commit(SkillContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!Validate(context))
        {
            throw new InvalidOperationException(
                "SelfDrawnWith13Orphans cannot be committed: the hand is not a thirteen-orphans hand.");
        }
    }
}
