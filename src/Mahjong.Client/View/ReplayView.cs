using System.Globalization;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;

namespace Mahjong.Client.View;

/// <summary>
/// 同构全景回放视图（D25）：彻底移除第二份手牌/副露/弃牌账本，
/// 直接实例化全景（255）镜像模式 <see cref="GameSession"/>（<see cref="MirrorSyncChannel"/> +
/// 4 个 <see cref="SpectatorNullProxy"/>），统一经 <see cref="TableViewProjection.Project(GameSession, ContentCatalog, byte, ushort?, string, IReadOnlyList{CommandVerb}, IReadOnlyList{ushort}?, IReadOnlyList{string}?, IReadOnlyList{TileView}?, ushort?, int, string?, IReadOnlyList{IReadOnlyList{TileView}}?, IReadOnlyList{ushort?}?, IReadOnlyList{bool}?, TenpaiHintBuilder?, bool)"/>
/// 渲染，并通过 <see cref="MirrorCatchupRunner"/> 完成零表现回调的静默选局与双向拖动追帧。
/// </summary>
public sealed class ReplayView
{
    private readonly ContentCatalog _content;
    private readonly TableCatalog _tables;
    private readonly SessionConfig _config;
    private readonly ushort[] _avatarIds;
    private readonly string[] _playerNames;
    private readonly bool[] _isBotBySeat;

    private MirrorSyncChannel _channel = null!;
    private PresentationTracker _tracker = null!;
    private DetachablePresentationSink _presentation = null!;
    private GameSession _mirror = null!;
    private MirrorCatchupRunner _catchup = null!;

    /// <summary>创建全景回放视图并初始化未推进的镜像会话。</summary>
    public ReplayView(ContentCatalog content, TableCatalog tables, ReplayHeader header)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(header);

        _content = content;
        _tables = tables;
        _config = BuildConfig(header, content);
        _avatarIds = new ushort[GameState.PlayerCount];
        _playerNames = new string[GameState.PlayerCount];
        _isBotBySeat = new bool[GameState.PlayerCount];
        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (seat < header.Seats.Count)
            {
                _avatarIds[seat] = header.Seats[seat].AvatarId == 0
                    ? (ushort)(seat + 1)
                    : header.Seats[seat].AvatarId;
                _playerNames[seat] = string.IsNullOrWhiteSpace(header.Seats[seat].Name)
                    ? PlayerName((byte)seat)
                    : header.Seats[seat].Name;
                _isBotBySeat[seat] = header.Seats[seat].IsBot;
            }
            else
            {
                _avatarIds[seat] = (ushort)(seat + 1);
                _playerNames[seat] = PlayerName((byte)seat);
            }
        }

        Reset();
    }

    /// <summary>当前全景镜像会话实例。</summary>
    public GameSession Session => _mirror;

    /// <summary>当前全景镜像局面状态。</summary>
    public GameState State => _mirror.State;

    /// <summary>当前镜像会话是否已终局。</summary>
    public bool IsGameOver => _mirror.IsGameOver;

    /// <summary>四座头像 ID（按绝对座位 0–3）。</summary>
    public IReadOnlyList<ushort> AvatarIds => _avatarIds;

    /// <summary>四座显示昵称（按绝对座位 0–3）。</summary>
    public IReadOnlyList<string> PlayerNames => _playerNames;

    /// <summary>四座是否为原生 Bot（按绝对座位 0–3）。</summary>
    public IReadOnlyList<bool> IsBotBySeat => _isBotBySeat;

    /// <summary>构建当前局已揭示马牌视图列表（未翻马返回 null）。</summary>
    public IReadOnlyList<TileView>? BuildHorseViews() => _tracker.BuildHorseViews();

    /// <summary>统计指定赢家座位在本局中的中马数。</summary>
    public int CountHorseHits(byte winnerSeat) => _tracker.CountHorseHits(winnerSeat);

    /// <summary>构建四座局末摊牌视图列表（按绝对座位 0–3）。</summary>
    public IReadOnlyList<IReadOnlyList<TileView>> BuildRevealedViews() => _tracker.BuildRevealedViews();

    /// <summary>正常播放进入新局时触发（<c>roundNo</c>、<c>bankerSeat</c>、<c>dealerStreak</c>）；静默追帧期由 <see cref="DetachablePresentationSink"/> 自动屏蔽。</summary>
    public event Action<byte, byte, byte>? RoundStarted;

    /// <summary>正常播放摸牌时触发（<c>seat</c>、<c>tile</c>）；静默追帧期自动屏蔽。</summary>
    public event Action<byte, Tile>? Drew;

    /// <summary>正常播放弃牌时触发（<c>seat</c>、<c>tile</c>）；静默追帧期自动屏蔽。</summary>
    public event Action<byte, Tile>? Discarded;

    /// <summary>正常播放碰/杠副露时触发（<c>seat</c>、<c>kind</c>）；静默追帧期自动屏蔽。</summary>
    public event Action<byte, MeldKind>? MeldOccurred;

    /// <summary>正常播放单局结束时触发（<c>result</c>）；静默追帧期自动屏蔽。</summary>
    public event Action<RoundResult>? RoundEnded;

    /// <summary>正常播放触发首轮跟庄时触发（<c>bankerSeat</c>）；静默追帧期自动屏蔽。</summary>
    public event Action<byte>? FirstRoundFollowDiscardOccurred;

    /// <summary>正常播放第 4 副明副露落地锁定承包时触发（<c>winnerSeat</c>、<c>payerSeat</c>）；静默追帧期自动屏蔽。</summary>
    public event Action<byte, byte>? TwelveCardsContractArmed;

    /// <summary>重置镜像会话与追帧器，回到初始状态。</summary>
    public void Reset()
    {
        _channel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        _tracker = new PresentationTracker(
            _content,
            () => _mirror is null ? default : _mirror.CurrentJoker,
            (roundNo, bankerSeat, dealerStreak) => RoundStarted?.Invoke(roundNo, bankerSeat, dealerStreak),
            (seat, tile) => Drew?.Invoke(seat, tile),
            (seat, tile) => Discarded?.Invoke(seat, tile),
            (seat, kind) => MeldOccurred?.Invoke(seat, kind),
            result => RoundEnded?.Invoke(result),
            bankerSeat => FirstRoundFollowDiscardOccurred?.Invoke(bankerSeat),
            (winnerSeat, payerSeat) => TwelveCardsContractArmed?.Invoke(winnerSeat, payerSeat));
        _presentation = new DetachablePresentationSink(_tracker, initiallyDetached: false);
        _mirror = LocalSessionFactory.CreateMirror(
            _config,
            _content,
            _tables,
            _channel,
            presentation: _presentation);
        _mirror.Start();
        _catchup = new MirrorCatchupRunner(_mirror, _channel, _presentation);
    }

    /// <summary>正常逐帧播放：将单帧同步记录入队并驱动镜像消化完毕。</summary>
    public void ApplyFrame(IReadOnlyList<ReplayFrame> frameRecords)
    {
        ArgumentNullException.ThrowIfNull(frameRecords);
        EnqueueFrames(frameRecords);
        DrainMirrorAttached();
    }

    /// <summary>
    /// 静默选局/双向拖动追帧：重置镜像会话，将从头到目标帧的全部同步记录入队，
    /// 经 <see cref="MirrorCatchupRunner"/> 在 <see cref="UiAttachMode.Detached"/> 态快进消化至排空再恢复。
    /// </summary>
    public void SeekSilent(IReadOnlyList<ReplayFrame> prefixRecords)
    {
        ArgumentNullException.ThrowIfNull(prefixRecords);
        Reset();
        EnqueueFrames(prefixRecords);
        _catchup.RunToCompletion();
    }

    /// <summary>复算当前全景终态哈希并与 Trailer 32 字节摘要逐字节比对。</summary>
    public bool VerifyFinalPublicStateHash(ReadOnlySpan<byte> expectedHash32)
    {
        if (expectedHash32.Length != ReplayFormat.ContentHashSize)
        {
            return false;
        }

        string actualHex = StateHash.ComputePublicView(_mirror.State, SyncStreamViewer.PanoramaSeat);
        byte[] actualBytes = Convert.FromHexString(actualHex);
        return actualBytes.AsSpan().SequenceEqual(expectedHash32);
    }

    /// <summary>只改状态行文案（用于拖动进度条预览），不动镜像状态。</summary>
    public void SetStatusLine(string statusLine)
    {
        ArgumentNullException.ThrowIfNull(statusLine);
        _tracker.SetStatusLine(statusLine);
    }

    /// <summary>统一经 <see cref="TableViewProjection.Project(GameSession, ContentCatalog, byte, ushort?, string, IReadOnlyList{CommandVerb}, IReadOnlyList{ushort}?, IReadOnlyList{string}?, IReadOnlyList{TileView}?, ushort?, int, string?, IReadOnlyList{IReadOnlyList{TileView}}?, IReadOnlyList{ushort?}?, IReadOnlyList{bool}?, TenpaiHintBuilder?, bool)"/> 投影全景牌桌快照。</summary>
    public TableViewState Build() =>
        TableViewProjection.Project(
            _mirror,
            _content,
            TableViewProjection.PanoramaSeat,
            selectedTileId: null,
            _tracker.StatusLine,
            Array.Empty<CommandVerb>(),
            _avatarIds,
            _playerNames,
            _tracker.BuildHorseViews(),
            _tracker.LastDiscardTileId == 0 ? null : _tracker.LastDiscardTileId,
            countdownSeconds: -1,
            spectatorModeLabel: "全景回放",
            revealedBySeat: null,
            _tracker.LastDrawnTileIds,
            _tracker.HasDrawnTile,
            isBotBySeat: _isBotBySeat,
            pendingSupplementKong: _tracker.PendingSupplementKong);

    private void EnqueueFrames(IReadOnlyList<ReplayFrame> frames)
    {
        long maxTick = _channel.CurrentAuthorityTick;
        for (int index = 0; index < frames.Count; index++)
        {
            ReplayFrame frame = frames[index];
            _channel.Enqueue(frame.Record);
            if (frame.AuthorityTick > maxTick)
            {
                maxTick = frame.AuthorityTick;
            }
        }

        if (maxTick > _channel.CurrentAuthorityTick)
        {
            _channel.EnqueueBatch(Array.Empty<SyncRecord>(), maxTick);
        }
    }

    private void DrainMirrorAttached()
    {
        const int maxSteps = 4096;
        for (int step = 0; step < maxSteps; step++)
        {
            if (_mirror.IsGameOver || (_channel.PendingCount == 0 && _channel.PendingSeatControlCount == 0))
            {
                return;
            }

            long appliedBefore = _channel.LastAppliedSeq;
            int pendingBefore = _channel.PendingCount;
            int controlsBefore = _channel.PendingSeatControlCount;

            _mirror.Step(_mirror.Tick + 1);

            bool progressed = _channel.LastAppliedSeq != appliedBefore
                || _channel.PendingCount != pendingBefore
                || _channel.PendingSeatControlCount != controlsBefore;
            if (!progressed)
            {
                return;
            }
        }
    }

    private static SessionConfig BuildConfig(ReplayHeader header, ContentCatalog content)
    {
        SessionConfig defaults = new(HumanSeat: null, BotCount: GameState.PlayerCount, TickRate: header.TickRate);
        int turnTimeout = defaults.TurnTimeoutTicks;
        int responseTimeout = defaults.ResponseTimeoutTicks;
        int roundContinueTimeout = defaults.RoundContinueTimeoutTicks;
        foreach (ReplaySettingsEntry entry in header.Settings)
        {
            if (string.Equals(entry.Key, ReplayFormat.TurnTimeoutKey, StringComparison.Ordinal)
                && int.TryParse(entry.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedTurn)
                && parsedTurn >= 1)
            {
                turnTimeout = parsedTurn;
            }
            else if (string.Equals(entry.Key, ReplayFormat.ResponseTimeoutKey, StringComparison.Ordinal)
                && int.TryParse(entry.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedResponse)
                && parsedResponse >= 1)
            {
                responseTimeout = parsedResponse;
            }
            else if (string.Equals(entry.Key, ReplayFormat.RoundContinueTimeoutKey, StringComparison.Ordinal)
                && int.TryParse(entry.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedContinue))
            {
                roundContinueTimeout = parsedContinue;
            }
        }

        MatchRules rules = MatchRulesCodec.ParseOrDefault(header.Settings, content);
        return new SessionConfig(
            HumanSeat: null,
            BotCount: GameState.PlayerCount,
            TickRate: header.TickRate,
            TurnTimeoutTicks: turnTimeout,
            ResponseTimeoutTicks: responseTimeout,
            RoundContinueTimeoutTicks: roundContinueTimeout,
            Rules: rules);
    }

    private static string PlayerName(byte seat) => "玩家" + (seat + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>纯表现装饰跟踪器：仅记录状态行、马牌、最后摸牌/弃牌高亮，绝不维护手牌/副露/弃牌/分数账本。</summary>
    private sealed class PresentationTracker : IPresentationSink
    {
        private readonly ContentCatalog _content;
        private readonly Func<TileType> _jokerProvider;
        private readonly Action<byte, byte, byte>? _onRoundStarted;
        private readonly Action<byte, Tile>? _onDrew;
        private readonly Action<byte, Tile>? _onDiscarded;
        private readonly Action<byte, MeldKind>? _onMeld;
        private readonly Action<RoundResult>? _onRoundEnded;
        private readonly Action<byte>? _onFirstRoundFollowDiscard;
        private readonly Action<byte, byte>? _onTwelveCardsContractArmed;
        private readonly List<(byte HorseSeat, ushort TileId)> _horses = [];
        private readonly List<ushort>[] _revealedIds = [[], [], [], []];
        private sbyte _roundWinnerSeat = -1;

        internal PresentationTracker(
            ContentCatalog content,
            Func<TileType> jokerProvider,
            Action<byte, byte, byte>? onRoundStarted = null,
            Action<byte, Tile>? onDrew = null,
            Action<byte, Tile>? onDiscarded = null,
            Action<byte, MeldKind>? onMeld = null,
            Action<RoundResult>? onRoundEnded = null,
            Action<byte>? onFirstRoundFollowDiscard = null,
            Action<byte, byte>? onTwelveCardsContractArmed = null)
        {
            _content = content;
            _jokerProvider = jokerProvider;
            _onRoundStarted = onRoundStarted;
            _onDrew = onDrew;
            _onDiscarded = onDiscarded;
            _onMeld = onMeld;
            _onRoundEnded = onRoundEnded;
            _onFirstRoundFollowDiscard = onFirstRoundFollowDiscard;
            _onTwelveCardsContractArmed = onTwelveCardsContractArmed;
        }

        internal string StatusLine { get; private set; } = "全景回放";

        internal ushort LastDiscardTileId { get; private set; }

        internal (byte Seat, Tile Tile)? PendingSupplementKong { get; private set; }

        internal ushort?[] LastDrawnTileIds { get; } = new ushort?[GameState.PlayerCount];

        internal bool[] HasDrawnTile { get; } = new bool[GameState.PlayerCount];

        internal void SetStatusLine(string statusLine) => StatusLine = statusLine;

        internal IReadOnlyList<TileView>? BuildHorseViews()
        {
            if (_horses.Count == 0)
            {
                return null;
            }

            TileType currentJoker = _jokerProvider();
            bool jokerActive = currentJoker.Id < 34
                && (byte)currentJoker.Suit is >= (byte)SuitType.Character and <= (byte)SuitType.Dragon;
            var views = new TileView[_horses.Count];
            for (int index = 0; index < _horses.Count; index++)
            {
                (byte horseSeat, ushort tileId) = _horses[index];
                TileType type = _content.GetTileType((ushort)((tileId - 1) / 4));
                bool isJoker = jokerActive && currentJoker.Id == type.Id;
                views[index] = new TileView(
                    tileId,
                    TableViewProjection.Label(type),
                    isJoker,
                    type,
                    IsWinning: _roundWinnerSeat >= 0 && horseSeat == _roundWinnerSeat);
            }

            return views;
        }

        internal int CountHorseHits(byte winnerSeat)
        {
            int count = 0;
            for (int index = 0; index < _horses.Count; index++)
            {
                if (_horses[index].HorseSeat == winnerSeat)
                {
                    count++;
                }
            }

            return count;
        }

        internal IReadOnlyList<IReadOnlyList<TileView>> BuildRevealedViews()
        {
            TileType currentJoker = _jokerProvider();
            bool jokerActive = currentJoker.Id < MatchRules.TotalTileTypeCount
                && (byte)currentJoker.Suit is >= (byte)SuitType.Character and <= (byte)SuitType.Dragon;
            var result = new IReadOnlyList<TileView>[GameState.PlayerCount];
            for (int seat = 0; seat < GameState.PlayerCount; seat++)
            {
                List<ushort> ids = _revealedIds[seat];
                if (ids.Count == 0)
                {
                    result[seat] = Array.Empty<TileView>();
                    continue;
                }

                bool isWinner = _roundWinnerSeat >= 0 && seat == _roundWinnerSeat;
                int sortableCount = isWinner ? ids.Count - 1 : ids.Count;
                var toSort = new Tile[sortableCount];
                for (int index = 0; index < sortableCount; index++)
                {
                    ushort id = ids[index];
                    toSort[index] = new Tile(id, _content.GetTileType((ushort)((id - 1) / 4)));
                }

                IReadOnlyList<Tile> sorted = TableViewProjection.OrderForTableDisplay(
                    toSort,
                    jokerActive ? new JokerRule(JokerMode.FixedType, currentJoker) : new JokerRule(JokerMode.None, null),
                    lastDrawnTileId: null);
                var views = new TileView[ids.Count];
                for (int index = 0; index < sortableCount; index++)
                {
                    Tile tile = sorted[index];
                    bool isJoker = jokerActive && tile.Type.Id == currentJoker.Id;
                    views[index] = new TileView(
                        tile.Id,
                        TableViewProjection.Label(tile.Type),
                        isJoker,
                        tile.Type,
                        IsWinning: false);
                }

                if (isWinner)
                {
                    ushort winningId = ids[^1];
                    TileType type = _content.GetTileType((ushort)((winningId - 1) / 4));
                    bool isJoker = jokerActive && type.Id == currentJoker.Id;
                    views[^1] = new TileView(
                        winningId,
                        TableViewProjection.Label(type),
                        isJoker,
                        type,
                        IsWinning: true);
                }

                result[seat] = views;
            }

            return result;
        }

        public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak)
        {
            _horses.Clear();
            foreach (List<ushort> list in _revealedIds)
            {
                list.Clear();
            }

            _roundWinnerSeat = -1;
            LastDiscardTileId = 0;
            PendingSupplementKong = null;
            Array.Clear(LastDrawnTileIds);
            Array.Clear(HasDrawnTile);
            StatusLine = $"第 {roundNo} 局开始";
            _onRoundStarted?.Invoke(roundNo, bankerSeat, dealerStreak);
        }

        public void OnDealt(byte seat, IReadOnlyList<Tile> tiles)
        {
        }

        public void OnTurnStarted(byte seat, long deadlineTick) =>
            StatusLine = $"{PlayerName(seat)} 的回合";

        public void OnDrew(byte seat, Tile tile, ushort wallCount)
        {
            if (seat < GameState.PlayerCount)
            {
                LastDrawnTileIds[seat] = tile.IsUnknown ? null : tile.Id;
                HasDrawnTile[seat] = true;
            }

            StatusLine = $"{PlayerName(seat)} 摸牌";
            _onDrew?.Invoke(seat, tile);
        }

        public void OnDiscarded(byte seat, int slot, Tile tile)
        {
            if (seat < GameState.PlayerCount)
            {
                LastDrawnTileIds[seat] = null;
                HasDrawnTile[seat] = false;
            }

            LastDiscardTileId = tile.IsUnknown ? (ushort)0 : tile.Id;
            StatusLine = $"{PlayerName(seat)} 打出 {TableViewProjection.LabelOfCardId(_content, tile.Id)}";
            _onDiscarded?.Invoke(seat, tile);
        }

        public void OnSupplementKongDeclared(byte seat, Tile tile)
        {
            if (seat < GameState.PlayerCount)
            {
                LastDrawnTileIds[seat] = null;
                HasDrawnTile[seat] = false;
            }

            PendingSupplementKong = (seat, tile);
            StatusLine = $"{PlayerName(seat)} 补杠 {TableViewProjection.LabelOfCardId(_content, tile.Id)}";
            _onMeld?.Invoke(seat, MeldKind.KongSupplement);
        }

        public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
        {
            if (seat < GameState.PlayerCount)
            {
                LastDrawnTileIds[seat] = null;
                HasDrawnTile[seat] = false;
            }

            bool alreadyAnnounced = kind == MeldKind.KongSupplement
                && PendingSupplementKong is { } pending
                && pending.Seat == seat;
            if (alreadyAnnounced)
            {
                PendingSupplementKong = null;
            }

            if (targetSeat != Meld.NoTargetSeat)
            {
                for (int index = 0; index < tiles.Count; index++)
                {
                    if (tiles[index].Id == LastDiscardTileId)
                    {
                        LastDiscardTileId = 0;
                        break;
                    }
                }
            }

            StatusLine = $"{PlayerName(seat)} {TableViewProjection.MeldAbbreviation(kind)}";
            if (!alreadyAnnounced)
            {
                _onMeld?.Invoke(seat, kind);
            }
        }

        public void OnHorseRevealed(byte horseSeat, Tile tile)
        {
            if (!tile.IsUnknown)
            {
                _horses.Add((horseSeat, tile.Id));
                StatusLine = $"翻马：{PlayerName(horseSeat)} {TableViewProjection.LabelOfCardId(_content, tile.Id)}";
            }
        }

        public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles)
        {
            if (seat >= GameState.PlayerCount)
            {
                return;
            }

            List<ushort> list = _revealedIds[seat];
            list.Clear();
            for (int index = 0; index < tiles.Count; index++)
            {
                if (!tiles[index].IsUnknown)
                {
                    list.Add(tiles[index].Id);
                }
            }
        }

        public void OnRoundEnded(RoundResult result)
        {
            PendingSupplementKong = null;
            _roundWinnerSeat = result.IsDraw ? (sbyte)-1 : (sbyte)result.WinnerSeat;
            StatusLine = result.IsDraw
                ? $"第 {result.RoundNo} 局流局"
                : $"第 {result.RoundNo} 局 {PlayerName(result.WinnerSeat)} 胡牌";
            _onRoundEnded?.Invoke(result);
        }

        public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId) =>
            StatusLine = "回放结束";

        public void OnSeatStateChanged(byte seat, SeatState state)
        {
        }

        public void OnFirstRoundFollowDiscard(byte bankerSeat)
        {
            StatusLine = $"首轮跟庄：{PlayerName(bankerSeat)} 赔三家";
            _onFirstRoundFollowDiscard?.Invoke(bankerSeat);
        }

        public void OnTwelveCardsContractArmed(byte winnerSeat, byte payerSeat)
        {
            StatusLine = $"十二张落地：{PlayerName(payerSeat)} 即将承包三家";
            _onTwelveCardsContractArmed?.Invoke(winnerSeat, payerSeat);
        }
    }
}
