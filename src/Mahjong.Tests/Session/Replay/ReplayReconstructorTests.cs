using System.Globalization;
using Mahjong.Core.Bot;
using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 校验协议 v4 终局 <see cref="SyncTag.ReplaySeed"/> 安全边界与 <see cref="ReplayReconstructor"/>
/// 从单座私有流 / 身份盲观战流本地重演生成全景 v2 `.mjr` 的逐字节一致性。
/// </summary>
public sealed class ReplayReconstructorTests
{
    private const int MaxSteps = 200_000;

    [Fact]
    public void ReplaySeed_NeverAppearsBeforeGameOver_AndReconstructsIdenticalPanoramaHash()
    {
        const ulong seed = 20261227UL;
        const int tickRate = 10;
        var wins = new WinChecker(ReplayGoldenFixture.Tables);
        TileType joker = ReplayGoldenFixture.Content.Joker.Mode == JokerMode.FixedType
            && ReplayGoldenFixture.Content.Joker.Type.HasValue
            ? ReplayGoldenFixture.Content.Joker.Type.GetValueOrDefault()
            : default;
        var policy = new SimpleBotPolicy(wins, new CardAndSkillVerifier(wins, joker));
        SessionConfig config = new(HumanSeat: null, BotCount: GameState.PlayerCount, TickRate: tickRate);

        GameSession authority = LocalSessionFactory.CreateFourBots(
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            seed,
            tickRate,
            replayId: "0123456789abcdef",
            botPolicy: policy);
        authority.Start();

        SyncStreamHub hub = authority.StreamHub!;
        int steps = 0;
        while (!authority.IsGameOver)
        {
            Assert.True(steps < MaxSteps, "四 Bot 会话未在最大步数内终局。");
            // 只要尚未终局，任何视角流均不得提前泄露 ReplaySeed。
            foreach (ISyncStream stream in hub.AllStreams)
            {
                Assert.DoesNotContain(
                    stream.GetRecordsFrom(1),
                    static r => r.Kind == SyncKind.SyncValue && r.SyncValue.Tag == SyncTag.ReplaySeed);
            }

            authority.Step(authority.Tick + 1);
            steps++;
        }

        string expectedPanoramaHash = StateHash.ComputePublicView(authority.State, SyncStreamViewer.PanoramaSeat);

        using ReplayTempDirectory temp = new();
        // 分别验证从 0 号座私有流与身份盲观战流都能重演出完全一致的全景 .mjr。
        ISyncStream[] limitedStreams = [hub.ForSeat(0), hub.ForSpectator()];
        for (int index = 0; index < limitedStreams.Length; index++)
        {
            IReadOnlyList<SyncRecord> records = limitedStreams[index].GetRecordsFrom(1);
            SyncRecord seedRecord = Assert.Single(
                records,
                static r => r.Kind == SyncKind.SyncValue && r.SyncValue.Tag == SyncTag.ReplaySeed);
            ulong receivedSeed = unchecked((ulong)seedRecord.SyncValue.Value);
            Assert.Equal(seed, receivedSeed);

            List<ActionAnswerPayload> answers = [];
            for (int r = 0; r < records.Count; r++)
            {
                if (records[r].Kind == SyncKind.ActionAnswer)
                {
                    answers.Add(records[r].ActionAnswer);
                }
            }

            string outputPath = temp.PathOf($"reconstructed-{index}.mjr");
            ReplayReconstructResult result = ReplayReconstructor.ReconstructToFile(
                config,
                ReplayGoldenFixture.Content,
                ReplayGoldenFixture.Tables,
                receivedSeed,
                answers,
                BuildHeader(seed, tickRate),
                outputPath,
                replayId: "fedcba9876543210",
                expectedPublicStateHash: expectedPanoramaHash,
                expectedHashViewerSeat: SyncStreamViewer.PanoramaSeat);

            Assert.True(result.Succeeded, result.Error);
            Assert.True(File.Exists(outputPath));

            using ReplaySource reopened = ReplaySource.Open(outputPath, ReplayGoldenFixture.Content);
            Assert.True(reopened.IsCompleted);
            Assert.Equal(expectedPanoramaHash, Convert.ToHexStringLower(reopened.FinalStateHash.Span));
        }
    }

    [Fact]
    public void RoundContinueInfiniteWait_WithHumanSeat_ReconstructsIdenticalPanoramaHash()
    {
        const ulong seed = 20261228UL;
        const int tickRate = 10;
        var wins = new WinChecker(ReplayGoldenFixture.Tables);
        TileType joker = ReplayGoldenFixture.Content.Joker.Mode == JokerMode.FixedType
            && ReplayGoldenFixture.Content.Joker.Type.HasValue
            ? ReplayGoldenFixture.Content.Joker.Type.GetValueOrDefault()
            : default;
        var verifier = new CardAndSkillVerifier(wins, joker);
        var policy = new SimpleBotPolicy(wins, verifier);
        SessionConfig config = new(
            HumanSeat: 0,
            BotCount: GameState.PlayerCount - 1,
            TickRate: tickRate,
            RoundContinueTimeoutTicks: -1);

        GameSession? authority = null;
        Func<long> tickProvider = () => authority is null ? 0 : authority.CurrentStepTick;
        IPlayerProxy[] proxies = new IPlayerProxy[GameState.PlayerCount];
        proxies[0] = new AutoContinueProxy(0, new BotPlayerProxy(0, policy, tickRate, tickProvider));
        for (byte seat = 1; seat < GameState.PlayerCount; seat++)
        {
            proxies[seat] = new BotPlayerProxy(seat, policy, tickRate, tickProvider);
        }

        authority = LocalSessionFactory.CreateAuthority(
            config,
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            seed,
            proxies: proxies,
            replayId: "1122334455667788",
            botPolicy: policy);
        authority.Start();

        int steps = 0;
        while (!authority.IsGameOver)
        {
            Assert.True(steps < MaxSteps, "含续局确认的会话未在最大步数内终局。");
            authority.Step(authority.Tick + 1);
            steps++;
        }

        Assert.Equal(RoundController.TotalRounds, authority.RoundResults.Count);
        string expectedPanoramaHash = StateHash.ComputePublicView(authority.State, SyncStreamViewer.PanoramaSeat);

        SyncStreamHub hub = authority.StreamHub!;
        using ReplayTempDirectory temp = new();
        ISyncStream[] limitedStreams = [hub.ForSeat(0), hub.ForSpectator()];
        for (int index = 0; index < limitedStreams.Length; index++)
        {
            IReadOnlyList<SyncRecord> records = limitedStreams[index].GetRecordsFrom(1);
            SyncRecord seedRecord = Assert.Single(
                records,
                static r => r.Kind == SyncKind.SyncValue && r.SyncValue.Tag == SyncTag.ReplaySeed);
            ulong receivedSeed = unchecked((ulong)seedRecord.SyncValue.Value);

            List<ActionAnswerPayload> answers = [];
            for (int r = 0; r < records.Count; r++)
            {
                if (records[r].Kind == SyncKind.ActionAnswer)
                {
                    answers.Add(records[r].ActionAnswer);
                }
            }

            string outputPath = temp.PathOf($"reconstructed-continue-{index}.mjr");
            ReplayReconstructResult result = ReplayReconstructor.ReconstructToFile(
                config,
                ReplayGoldenFixture.Content,
                ReplayGoldenFixture.Tables,
                receivedSeed,
                answers,
                BuildHeader(seed, tickRate),
                outputPath,
                replayId: "8877665544332211",
                expectedPublicStateHash: expectedPanoramaHash,
                expectedHashViewerSeat: SyncStreamViewer.PanoramaSeat);

            Assert.True(result.Succeeded, result.Error);
            using ReplaySource reopened = ReplaySource.Open(outputPath, ReplayGoldenFixture.Content);
            Assert.True(reopened.IsCompleted);
            Assert.Equal(RoundController.TotalRounds, reopened.Rounds.Count);
            Assert.Equal(expectedPanoramaHash, Convert.ToHexStringLower(reopened.FinalStateHash.Span));
        }
    }

    /// <summary>在 <see cref="DecisionKind.RoundContinue"/> 首拍自动回 Pass，其余决策转交 Bot 代理。</summary>
    private sealed class AutoContinueProxy : IPlayerProxy
    {
        private readonly IPlayerProxy _inner;
        private bool _isRoundContinue;

        internal AutoContinueProxy(byte seat, IPlayerProxy inner)
        {
            Seat = seat;
            _inner = inner;
        }

        public byte Seat { get; }

        public void BeginDecision(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier)
        {
            _isRoundContinue = context.Kind == DecisionKind.RoundContinue;
            if (!_isRoundContinue)
            {
                _inner.BeginDecision(in context, localState, verifier);
            }
        }

        public bool TryPollSubmission(long decisionId, out GameCommand command)
        {
            if (_isRoundContinue)
            {
                command = new GameCommand(0, 0, Seat, CommandVerb.Pass, 0, 0, decisionId);
                return true;
            }

            return _inner.TryPollSubmission(decisionId, out command);
        }

        public void EndDecision(long decisionId)
        {
            if (!_isRoundContinue)
            {
                _inner.EndDecision(decisionId);
            }

            _isRoundContinue = false;
        }
    }

    private static ReplayHeader BuildHeader(ulong seed, byte tickRate)
    {
        ReplaySeatInfo[] seats = new ReplaySeatInfo[ReplayFormat.SeatCount];
        for (byte seat = 0; seat < seats.Length; seat++)
        {
            seats[seat] = new ReplaySeatInfo(
                seat,
                new byte[ReplayFormat.ContentHashSize],
                "玩家" + (seat + 1).ToString(CultureInfo.InvariantCulture),
                (ushort)(seat + 1),
                IsBot: true);
        }

        ReplaySettingsEntry[] settings =
        [
            new(ReplayFormat.RulesKey, RulesVersion.Value.ToString(CultureInfo.InvariantCulture)),
            new(ReplayFormat.TurnTimeoutKey, "600"),
            new(ReplayFormat.ResponseTimeoutKey, "150"),
        ];

        return new ReplayHeader(
            ProtocolVersion.Value,
            RulesVersion.Value,
            ReplayGoldenFixture.Content.ContentHash,
            tickRate,
            unchecked((long)seed),
            createdAtUnixMs: 1_700_000_000_000,
            ReplayFormat.SeatCount,
            seats,
            settings);
    }
}
