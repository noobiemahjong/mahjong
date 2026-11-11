using System.Globalization;
using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// 断言 1：录制终态 hash——夹具常量、夹具 Trailer 的 32 字节、<see cref="ReplayReader.FinalStateHash"/>
/// 三处同值，且都是 64 位小写 hex。
/// 三处属同源复述：常量即取自该 32 字节，<see cref="ReplayReader.FinalStateHash"/> 又读同一 Trailer 字段；
/// 唯一独立证据是同 seed 同脚本重录时由 <see cref="StateHash.Compute"/> 现算的终态。
/// 重录走真实会话与 <see cref="ReplayRecorder"/>，文件只写测试临时目录；比较 hash 与结构字段，
/// 不比较整文件字节（Header 的 createdAtUnixMs、GameEnded 的 replayId 与 Trailer 的 sha256Body 每次不同）。
/// </summary>
public sealed class ReplayGoldenFinalStateHashTests
{
    /// <summary>整场推进的步数上限：夹具 709 个顶层帧，越界说明流程未收敛。</summary>
    private const int MaxSteps = 200_000;

    /// <summary>重录用回放 id：16 位小写 hex，与 SinglePlayer 命名口径一致。</summary>
    private const string RerecordReplayId = "0123456789abcdef";

    [Fact]
    public void FinalStateHash_ConstantTrailerAndSameSeedRerecord_AreEqual()
    {
        string expected = ReplayGoldenFixture.FinalStateHash;
        Assert.Matches("^[0-9a-f]{64}$", expected);

        byte[] file = ReplayGoldenFixture.ReadBytes();
        // 常量即取自该 32 字节：此处是同源复述，只证明常量与文件一致，不作独立证据。
        Assert.Equal(expected, Convert.ToHexStringLower(ReplayGoldenFixture.TrailerFinalStateHash(file)));

        using (ReplayReader reader = ReplayReader.Open(ReplayGoldenFixture.FilePath))
        {
            Assert.True(reader.IsCompleted);
            // FinalStateHash 同样读 Trailer 的 32 字节：与上面同源，与常量相等是恒等复述。
            Assert.Equal(expected, Convert.ToHexStringLower(reader.FinalStateHash.Span));
        }

        // 唯一独立证据：同 seed 同脚本重录后由 StateHash.Compute 现算的终态，与上面的常量/字段不同源。
        using ReplayTempDirectory temp = new();
        string rerecordedPath = temp.PathOf("rerecord-" + RerecordReplayId + ".mjr");
        using ReplayRecorder recorder = new(ReplayWriter.Create(rerecordedPath, BuildHeader()));
        GameSession session = LocalSessionFactory.CreateFourBots(
            ReplayGoldenFixture.Content,
            ReplayGoldenFixture.Tables,
            ReplayGoldenFixture.Seed,
            ReplayGoldenFixture.TickRate,
            recorder,
            RerecordReplayId);
        session.Start();

        int steps = 0;
        while (!session.IsGameOver)
        {
            Assert.True(steps < MaxSteps, "四 Bot 会话未在 " + MaxSteps + " 步内产出 GameEnded，重录不可用。");
            session.Step(session.Tick + 1);
            steps++;
        }

        string rerecordedHash = StateHash.Compute(session.State);
        Assert.False(recorder.IsFailed, "重录在整场结束前进入失败收尾，终态 hash 不能作为同脚本证据。");
        Assert.Matches("^[0-9a-f]{64}$", rerecordedHash);
        Assert.Equal(expected, rerecordedHash);

        using ReplayReader rerecorded = ReplayReader.Open(rerecordedPath);
        Assert.True(rerecorded.IsCompleted);
        Assert.Equal(expected, Convert.ToHexStringLower(rerecorded.FinalStateHash.Span));
        Assert.Equal(ReplayGoldenFixture.FrameCount, rerecorded.FrameCount);
    }

    /// <summary>重录的回放头：四座全 Bot、名字「玩家N」、零令牌摘要、三键 settings，内容摘要取真实内容目录。</summary>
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
