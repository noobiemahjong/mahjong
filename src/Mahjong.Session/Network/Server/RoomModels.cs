using Mahjong.Core.Rules;

namespace Mahjong.Session.Network;

/// <summary>公网房间生命周期状态。</summary>
public enum RoomLifecycleState : byte
{
    /// <summary>刚创建、尚无真人入座（60s 宽限后未加入则销毁）。</summary>
    Created = 0,

    /// <summary>大厅等待中（空置 10 分钟回收；终局回房后亦回到此态）。</summary>
    Waiting = 1,

    /// <summary>对局进行中（全部真人离线立即销毁，D13）。</summary>
    Playing = 2,

    /// <summary>已关闭并释放房间码。</summary>
    Closed = 3,
}

/// <summary><see cref="RoomManager"/> 配置项。</summary>
/// <param name="MaxRooms">进程内最大并发活动房间数。</param>
/// <param name="CreatedGraceSeconds">创建后无人入座的宽限秒数（默认 60s）。</param>
/// <param name="WaitingIdleSeconds">Waiting 空置回收秒数（默认 0：全员真人离房立即销毁；&gt;0 时按超时回收）。</param>
/// <param name="TickRate">会话逻辑 tick 率（默认 20Hz）。</param>
/// <param name="HandshakeTimeoutSeconds">TCP 握手超时秒数（默认 5s）。</param>
/// <param name="TurnTimeoutTicks">回合超时 tick（默认 1200 = 60s）。</param>
/// <param name="ResponseTimeoutTicks">响应窗口超时 tick（默认 300 = 15s）。</param>
/// <param name="RoundContinueTimeoutTicks">局间结算等待 tick（默认 500 = 25s）。</param>
/// <param name="SpectatorLimit">单房默认观战上限（默认 8）。</param>
/// <param name="MaxCodeGenerationAttempts">房间码冲突重试上限（默认 5）。</param>
/// <param name="ReturnToLobbyOnGameEnd">终局后是否复位为 Waiting 支持连开（默认 true）。</param>
/// <param name="GraceTicks">断线宽限 tick（默认 600 = 30s）。</param>
/// <param name="EnablePresentationPacing">是否启用服务端非阻塞表现节奏停顿（默认 false）。</param>
public sealed record RoomManagerOptions(
    int MaxRooms = 64,
    int CreatedGraceSeconds = 60,
    int WaitingIdleSeconds = 0,
    int TickRate = 20,
    int HandshakeTimeoutSeconds = 5,
    int TurnTimeoutTicks = 1200,
    int ResponseTimeoutTicks = 300,
    int RoundContinueTimeoutTicks = 500,
    int SpectatorLimit = 8,
    int MaxCodeGenerationAttempts = 5,
    bool ReturnToLobbyOnGameEnd = true,
    int GraceTicks = 600,
    bool EnablePresentationPacing = false);

/// <summary>建房请求参数。</summary>
/// <param name="Name">房间名；为空时回退为房间码。</param>
/// <param name="Password">可选房间密码；null 或空串表示无密码。</param>
/// <param name="MaxPlayers">最大真人数（1–4，默认 4）；开局不足部分由 Bot 补位。</param>
/// <param name="Rules">可选 D29 玩法规则；为 null 时取默认广东麻将规则。</param>
/// <param name="SpectatorLimit">可选单房观战上限；为 null 时取管理器默认值。</param>
public sealed record RoomCreateRequest(
    string Name,
    string? Password = null,
    int MaxPlayers = 4,
    MatchRules? Rules = null,
    int? SpectatorLimit = null);

/// <summary>建房失败原因。</summary>
public enum RoomCreateError : byte
{
    None = 0,
    InvalidRequest = 1,
    RoomLimitReached = 2,
    CodeConflict = 3,
}

/// <summary>建房结果。</summary>
public readonly record struct RoomCreateResult(
    bool Succeeded,
    RoomCreateError Error,
    string? Message,
    ManagedRoom? Room,
    string? HostToken)
{
    internal static RoomCreateResult Ok(ManagedRoom room, string hostToken) =>
        new(true, RoomCreateError.None, null, room, hostToken);

    internal static RoomCreateResult Fail(RoomCreateError error, string message) =>
        new(false, error, message, null, null);
}

/// <summary>HTTP 加入预检失败原因。</summary>
public enum RoomJoinPreflightError : byte
{
    None = 0,
    InvalidRequest = 1,
    NotFound = 2,
    WrongPassword = 3,
    RoomFull = 4,
    AlreadyPlaying = 5,
    SpectatorFull = 6,
}

/// <summary>HTTP 加入预检结果；实际座位与 playerToken 在 TCP Welcome 中分配。</summary>
public readonly record struct RoomJoinPreflightResult(
    bool Succeeded,
    RoomJoinPreflightError Error,
    string? Message,
    RoomSummary? Room)
{
    internal static RoomJoinPreflightResult Ok(RoomSummary room) =>
        new(true, RoomJoinPreflightError.None, null, room);

    internal static RoomJoinPreflightResult Fail(RoomJoinPreflightError error, string message) =>
        new(false, error, message, null);
}

/// <summary>开局请求失败原因。</summary>
public enum RoomStartError : byte
{
    None = 0,
    NotFound = 1,
    Unauthorized = 2,
    InvalidState = 3,
}

/// <summary>HTTP 开局请求结果。</summary>
public readonly record struct RoomStartResult(
    bool Succeeded,
    RoomStartError Error,
    string? Message)
{
    internal static RoomStartResult Ok() =>
        new(true, RoomStartError.None, null);

    internal static RoomStartResult Fail(RoomStartError error, string message) =>
        new(false, error, message);
}

/// <summary>房间对外只读摘要（列表、详情与 HTTP 响应用）。</summary>
public sealed record RoomSummary(
    string RoomCode,
    string Name,
    RoomLifecycleState State,
    int Players,
    int MaxPlayers,
    int Spectators,
    bool HasPassword,
    MatchRules Rules,
    DateTimeOffset CreatedAtUtc);
