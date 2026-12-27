using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Session.Replay;

/// <summary>
/// 终局本地回放重建结果。
/// </summary>
/// <param name="Succeeded">重建并校验通过、已原子落盘为 true。</param>
/// <param name="OutputPath">落盘文件路径；失败时为空串。</param>
/// <param name="Error">失败原因；成功时为 null。</param>
public readonly record struct ReplayReconstructResult(bool Succeeded, string OutputPath, string? Error);

/// <summary>
/// 终局回放重建器：结合权威端在终局下发的 <see cref="SyncTag.ReplaySeed"/> 与对局期间记录的
/// 全部公开 <see cref="ActionAnswerPayload"/>，在本地以确定性权威会话重演整场对局并写出标准全景 v2 `.mjr`。
/// 纯 C#、不引 Godot、NativeAOT 安全。
/// </summary>
public static class ReplayReconstructor
{
    private const int DefaultMaxSteps = 2_000_000;

    /// <summary>
    /// 使用 <paramref name="seed"/> 与 <paramref name="answers"/> 重演整场对局并原子写出到 <paramref name="outputPath"/>。
    /// 若提供 <paramref name="expectedPublicStateHash"/>，会校验终局公开视图哈希一致后才落盘。
    /// </summary>
    public static ReplayReconstructResult ReconstructToFile(
        SessionConfig config,
        ContentCatalog content,
        TableCatalog tables,
        ulong seed,
        IReadOnlyList<ActionAnswerPayload> answers,
        ReplayHeader header,
        string outputPath,
        string? replayId = null,
        string? expectedPublicStateHash = null,
        byte expectedHashViewerSeat = SyncStreamViewer.PanoramaSeat,
        int maxSteps = DefaultMaxSteps)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(answers);
        ArgumentNullException.ThrowIfNull(header);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        if (maxSteps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSteps), maxSteps, "最大步数必须为正。");
        }

        string fullOutputPath = Path.GetFullPath(outputPath);
        string? parentDir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            ReplayPaths.EnsureDirectory(parentDir);
        }

        string tempPath = fullOutputPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        var answersById = new Dictionary<long, ActionAnswerPayload>(answers.Count);
        for (int index = 0; index < answers.Count; index++)
        {
            ActionAnswerPayload answer = answers[index];
            answersById[answer.DecisionId] = answer;
        }

        IPlayerProxy[] proxies = new IPlayerProxy[GameState.PlayerCount];
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            proxies[seat] = new RecordedActionProxy(seat, answersById);
        }

        // 重演期全部座位都由 RecordedActionProxy 即时作答，避免因无真人输入等待 RoundContinue。
        SessionConfig replayConfig = config with
        {
            RoundContinueTimeoutTicks = 0,
        };

        try
        {
            using (ReplayRecorder recorder = new(ReplayWriter.Create(tempPath, header)))
            {
                GameSession session = LocalSessionFactory.CreateAuthority(
                    replayConfig,
                    content,
                    tables,
                    seed,
                    proxies: proxies,
                    presentation: null,
                    replayId: replayId ?? string.Empty,
                    recorder: recorder);
                session.Start();

                int steps = 0;
                while (!session.IsGameOver)
                {
                    if (steps >= maxSteps)
                    {
                        recorder.Fail("回放重演超出步数上限。");
                        TryDelete(tempPath);
                        return new ReplayReconstructResult(false, string.Empty, $"回放重演未在 {maxSteps} 步内结束。");
                    }

                    session.Step(session.Tick + 1);
                    steps++;
                }

                if (recorder.IsFailed)
                {
                    TryDelete(tempPath);
                    return new ReplayReconstructResult(false, string.Empty, "回放写入失败。");
                }

                if (!string.IsNullOrWhiteSpace(expectedPublicStateHash))
                {
                    string actualHash = StateHash.ComputePublicView(session.State, expectedHashViewerSeat);
                    if (!string.Equals(actualHash, expectedPublicStateHash, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(tempPath);
                        return new ReplayReconstructResult(
                            false,
                            string.Empty,
                            $"终态哈希不一致：期望 {expectedPublicStateHash}，实际 {actualHash}。");
                    }
                }
            }

            File.Move(tempPath, fullOutputPath, overwrite: true);
            return new ReplayReconstructResult(true, fullOutputPath, null);
        }
        catch (Exception exception)
        {
            TryDelete(tempPath);
            return new ReplayReconstructResult(false, string.Empty, exception.Message);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>按已记录的权威 <see cref="ActionAnswerPayload"/> 精确回放每座决策的代理。</summary>
    private sealed class RecordedActionProxy : IPlayerProxy
    {
        private readonly Dictionary<long, ActionAnswerPayload> _answersById;

        internal RecordedActionProxy(byte seat, Dictionary<long, ActionAnswerPayload> answersById)
        {
            Seat = seat;
            _answersById = answersById;
        }

        public byte Seat { get; }

        public void BeginDecision(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier)
        {
        }

        public bool TryPollSubmission(long decisionId, out GameCommand command)
        {
            if (!_answersById.TryGetValue(decisionId, out ActionAnswerPayload answer))
            {
                command = new GameCommand(0, 0, Seat, CommandVerb.Pass, 0, 0, decisionId);
                return true;
            }

            if (answer.Seat == Seat)
            {
                command = new GameCommand(0, 0, Seat, answer.Verb, answer.Slot, 0, decisionId);
                return true;
            }

            command = new GameCommand(0, 0, Seat, CommandVerb.Pass, 0, 0, decisionId);
            return true;
        }

        public void EndDecision(long decisionId)
        {
        }
    }
}
