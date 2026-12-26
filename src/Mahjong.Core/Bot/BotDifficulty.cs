namespace Mahjong.Core.Bot;

/// <summary>
/// Bot 策略难度档位：决定 <see cref="TableBotPolicy"/> 启用的评估与防守能力。
/// 三档均为严格确定性实现，不消费随机源。
/// </summary>
public enum BotDifficulty : byte
{
    /// <summary>简单：仅使用静态牌效表与基础听牌，不统计桌面余张、不做特殊牌型引导、见合法碰杠即执行。</summary>
    Easy = 0,

    /// <summary>普通：与默认 <see cref="TableBotPolicy"/> 行为一致（活听余张加权、七对 1 向听引导、碰后最优弃牌、护听控杠）。</summary>
    Normal = 1,

    /// <summary>困难：在普通档基础上开启十三幺高门槛顺势做牌、1 向听真实进张估算、本规则风险防守、七对深化与首轮跟庄。</summary>
    Hard = 2,
}
