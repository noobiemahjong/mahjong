using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Isomorphic;

/// <summary>
/// M2.6 T-3b 判据 C4、C5、C6 分层随机种子七端内存对拍套件：
/// 默认 20 种子冒烟（160 局）在日常 <c>dotnet test</c> 中运行；
/// 200 种子长测（1,600 局）标记 <c>[Trait("Category", "LongRunning")]</c> 按需或收口执行。
/// 每决策点比对四座与全景 <c>ComputePublicView</c>、观战公开状态、七端 <c>DecisionTrace</c>
/// 以及全部弃牌/抢杠响应点的双端候选座位集一致性。
/// </summary>
[Collection("table-catalog")]
public sealed class RandomSeedParityTests
{
    private readonly TableCatalogFixture _fixture;

    public RandomSeedParityTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void C4_C5_C6_Smoke20Seeds_160Rounds_SevenWayParityZeroDesync()
    {
        int totalRounds = 0;
        int totalDecisions = 0;
        int totalResponses = 0;

        for (ulong seed = 1001; seed <= 1020; seed++)
        {
            var harness = new SevenWayParityHarness(SessionTestSupport.Content, _fixture.Catalog, seed);
            harness.RunToGameOver();
            totalRounds += harness.Authority.RoundResults.Count;
            totalDecisions += harness.VerifiedDecisionPoints;
            totalResponses += harness.VerifiedResponsePoints;
        }

        Assert.Equal(160, totalRounds);
        Assert.True(totalDecisions > 1_000);
        Assert.True(totalResponses > 500);
    }

    [Fact]
    [Trait("Category", "LongRunning")]
    public void C4_C5_C6_LongRunning200Seeds_1600Rounds_SevenWayParityZeroDesync()
    {
        int totalRounds = 0;
        int totalDecisions = 0;
        int totalResponses = 0;

        for (ulong seed = 2001; seed <= 2200; seed++)
        {
            var harness = new SevenWayParityHarness(SessionTestSupport.Content, _fixture.Catalog, seed);
            harness.RunToGameOver();
            totalRounds += harness.Authority.RoundResults.Count;
            totalDecisions += harness.VerifiedDecisionPoints;
            totalResponses += harness.VerifiedResponsePoints;
        }

        Assert.Equal(1_600, totalRounds);
        Assert.True(totalDecisions > 10_000);
        Assert.True(totalResponses > 5_000);
    }
}
