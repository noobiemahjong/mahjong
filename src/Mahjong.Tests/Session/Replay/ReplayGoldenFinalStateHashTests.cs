using System.Globalization;
using Mahjong.Core.Bot;
using Mahjong.Core.Content;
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
/// C7：金标终态哈希校验——同 seed 同构四 Bot 重录后 <see cref="StateHash.ComputePublicView(GameState, byte)"/>(255)
/// 与夹具 Trailer 32 字节 100% 匹配；播放端以全景（255）镜像 <see cref="GameSession"/> +
/// <see cref="MirrorCatchupRunner"/> 跑完全场后复算 <c>ComputePublicView(mirror.State, 255)</c> 逐字节一致。
/// </summary>
public sealed class ReplayGoldenFinalStateHashTests
{
    private const int MaxSteps = 200_000;
    private const string RerecordReplayId = "0123456789abcdef";

    [Fact]
    public void FinalStateHash_AuthorityRerecordAndMirrorReplay_MatchTrailerByteForByte()
    {
        string expected = ReplayGoldenFixture.FinalStateHash;
        Assert.Matches("^[0-9a-f]{64}$", expected);

        byte[] file = ReplayGoldenFixture.ReadBytes();
        Assert.Equal(expected, Convert.ToHexStringLower(ReplayGoldenFixture.TrailerFinalStateHash(file)));

        using (ReplayReader reader = ReplayReader.Open(ReplayGoldenFixture.FilePath))
        {
            Assert.True(reader.IsCompleted);
            Assert.Equal(expected, Convert.ToHexStringLower(reader.FinalStateHash.Span));
        }

        // 1. 权威同构重录：同 seed 20261031UL 跑满 8 局并写入临时 .mjr，复算 ComputePublicView(255)。
        using ReplayTempDirectory temp = new();
        string rerecordedPath = temp.PathOf("rerecord-" + RerecordReplayId + ".mjr");
        using ReplayRecorder recorder = new(ReplayWriter.Create(rerecordedPath, BuildHeader()));
        var goldenWins = new WinChecker(ReplayGoldenFixture.Tables);
        TileType goldenJoker = ReplayGoldenFixture.Content.Joker.Mode == JokerMode.FixedType
            && ReplayGoldenFixture.Content.Joker.Type.HasValue
            ? ReplayGoldenFixture.Content.Joker.Type.GetValueOrDefault()
            : default;
        var goldenPolicy = new SimpleBotPolicy(goldenWins, new CardAndSkillVerifier(goldenWins, goldenJoker));
        GameSession authority = LocalSessionFactory.CreateFourBots(
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            ReplayGoldenFixture.Seed,
            ReplayGoldenFixture.TickRate,
            replayId: RerecordReplayId,
            recorder: recorder,
            botPolicy: goldenPolicy);
        authority.Start();

        int steps = 0;
        while (!authority.IsGameOver)
        {
            Assert.True(steps < MaxSteps, "四 Bot 同构会话未在最大步数内终局。");
            authority.Step(authority.Tick + 1);
            steps++;
        }

        string rerecordedHash = StateHash.ComputePublicView(authority.State, SyncStreamViewer.PanoramaSeat);
        Assert.False(recorder.IsFailed);
        Assert.Equal(expected, rerecordedHash);

        using ReplayReader rerecorded = ReplayReader.Open(rerecordedPath);
        Assert.True(rerecorded.IsCompleted);
        Assert.Equal(expected, Convert.ToHexStringLower(rerecorded.FinalStateHash.Span));
        Assert.Equal(ReplayGoldenFixture.FrameCount, rerecorded.FrameCount);

        // 2. 播放端全景镜像复算：从金标 .mjr 喂入全景镜像 + MirrorCatchupRunner 跑完全场，复算 ComputePublicView(255)。
        using ReplaySource source = ReplayGoldenFixture.Open();
        var mirrorChannel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        var sink = new DetachablePresentationSink(NullPresentationSink.Instance);
        SessionConfig mirrorConfig = new(null, GameState.PlayerCount, source.TickRate);
        GameSession mirror = LocalSessionFactory.CreateMirror(
            mirrorConfig,
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            mirrorChannel,
            presentation: sink);
        mirror.Start();

        foreach (ReplayFrame frame in source.Frames)
        {
            mirrorChannel.Enqueue(frame.Record);
        }

        var runner = new MirrorCatchupRunner(mirror, mirrorChannel, sink);
        runner.RunToCompletion();

        Assert.True(mirror.IsGameOver);
        Assert.Equal(ReplayGoldenFixture.RoundCount, mirror.RoundResults.Count);
        string mirrorHash = StateHash.ComputePublicView(mirror.State, SyncStreamViewer.PanoramaSeat);
        Assert.Equal(expected, mirrorHash);
        Assert.Equal(source.FinalStateHash.ToArray(), Convert.FromHexString(mirrorHash));
    }

    private static ReplayHeader BuildHeader()
    {
        ReplaySeatInfo[] seats = new ReplaySeatInfo[ReplayFormat.SeatCount];
        for (byte seat = 0; seat < seats.Length; seat++)
        {
            seats[seat] = new ReplaySeatInfo(
                seat,
                new byte[ReplayFormat.ContentHashSize],
                "玩家" + (seat + 1).ToString(CultureInfo.InvariantCulture),
                0,
                true);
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
            ReplayGoldenFixture.TickRate,
            unchecked((long)ReplayGoldenFixture.Seed),
            createdAtUnixMs: 0,
            ReplayFormat.SeatCount,
            seats,
            settings);
    }
}
