using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// 命令入站（A3/A9/C3/C10）：座位绑定复核、<c>requestId</c> 0 与非 0 的一表判重、负值断开、
/// 观战/未加入连接收 Command 断开，以及 <c>GameCommand</c> 的字段来源（<c>Seq</c> = clientSeq、
/// <c>ReceivedTick</c> = 会话 tick）。用替身提交委托计数，不建真实 socket。
/// </summary>
public sealed class CommandIngressTests
{
    [Fact]
    public void BoundCommand_IsSubmittedWithSeatTickAndFields()
    {
        CommandIngress ingress = new();
        GameCommand captured = default;
        int calls = 0;

        bool handled = ingress.Handle(
            seat: 2,
            payload: CommandPayload(requestId: 0, clientSeq: 9, verb: (byte)CommandVerb.Kong, slot: 5, cardId: 17),
            receivedTick: 42,
            tryLobbyCommand: null,
            submit: (in GameCommand command) =>
            {
                calls++;
                captured = command;
                return new SubmitResult(true, null, 0);
            },
            out string? closeReason,
            out SubmitResult result);

        Assert.True(handled);
        Assert.Null(closeReason);
        Assert.True(result.Accepted);
        Assert.Equal(1, calls);
        Assert.Equal(9, captured.Seq);
        Assert.Equal(42, captured.ReceivedTick);
        Assert.Equal((byte)2, captured.Seat);
        Assert.Equal(CommandVerb.Kong, captured.Verb);
        Assert.Equal(5, captured.Slot);
        Assert.Equal((ushort)17, captured.CardId);
        Assert.Equal(0, captured.RequestId);
        Assert.Equal(0, ingress.AppliedCount);

        // verb 范围（F6）：1–5 全是合法游戏动词，逐个正常进 Submit，不被范围判定误伤。
        CommandIngress rangeIngress = new();
        int rangeCalls = 0;
        CommandSubmitter rangeSubmit = (in GameCommand _) =>
        {
            rangeCalls++;
            return new SubmitResult(true, null, 0);
        };

        foreach (byte verb in new byte[]
        {
            (byte)CommandVerb.Discard,
            (byte)CommandVerb.Pong,
            (byte)CommandVerb.Kong,
            (byte)CommandVerb.Win,
            (byte)CommandVerb.Pass,
        })
        {
            Assert.True(rangeIngress.Handle(
                0,
                CommandPayload(requestId: 0, clientSeq: verb, verb: verb),
                0,
                null,
                rangeSubmit,
                out string? rangeCloseReason,
                out _));
            Assert.Null(rangeCloseReason);
        }

        Assert.Equal(5, rangeCalls);
        Assert.Equal(0, rangeIngress.AppliedCount);
    }

    [Fact]
    public void RequestIdZero_IsNeverDeduplicatedAndNeverEntersTheTable()
    {
        CommandIngress ingress = new();
        int calls = 0;
        CommandSubmitter submit = (in GameCommand command) =>
        {
            calls++;
            return new SubmitResult(true, null, command.RequestId);
        };
        byte[] payload = CommandPayload(requestId: 0, clientSeq: 3, verb: (byte)CommandVerb.Discard);

        Assert.True(ingress.Handle(0, payload, 7, null, submit, out _, out _));
        Assert.True(ingress.Handle(0, payload, 7, null, submit, out _, out _));

        Assert.Equal(2, calls);
        Assert.Equal(0, ingress.AppliedCount);
    }

    [Fact]
    public void DuplicateRequestId_IsAnsweredFromTheTableWithoutSecondSubmit()
    {
        CommandIngress ingress = new();
        int calls = 0;
        CommandSubmitter submit = (in GameCommand command) =>
        {
            calls++;
            return new SubmitResult(true, "accepted", command.RequestId);
        };

        Assert.True(ingress.Handle(
            1,
            CommandPayload(requestId: 11, clientSeq: 1, verb: (byte)CommandVerb.Discard),
            4,
            null,
            submit,
            out _,
            out SubmitResult first));
        Assert.True(ingress.Handle(
            1,
            CommandPayload(requestId: 11, clientSeq: 2, verb: (byte)CommandVerb.Discard),
            5,
            null,
            submit,
            out _,
            out SubmitResult second));

        Assert.Equal(1, calls);
        Assert.Equal(first, second);
        Assert.Equal(11, first.RequestId);
        Assert.Equal(1, ingress.AppliedCount);

        // 业务拒绝（Accepted=false，如无开放请求/迟到）不是协议违规（F2）：不断开、不入表、同一 requestId 可重试。
        bool rejectedHandled = ingress.Handle(
            1,
            CommandPayload(requestId: 12, clientSeq: 3, verb: (byte)CommandVerb.Discard),
            6,
            null,
            (in GameCommand command) =>
            {
                calls++;
                return new SubmitResult(false, "no-open-request", command.RequestId);
            },
            out string? rejectedCloseReason,
            out SubmitResult rejected);

        Assert.True(rejectedHandled);
        Assert.Null(rejectedCloseReason);
        Assert.False(rejected.Accepted);
        Assert.Equal("no-open-request", rejected.Reason);
        Assert.Equal(2, calls);
        Assert.Equal(1, ingress.AppliedCount);
    }

    [Fact]
    public void NegativeRequestId_ClosesWithoutSubmit()
    {
        CommandIngress ingress = new();
        int calls = 0;

        SubmitResult Submit(in GameCommand command)
        {
            calls++;
            return new SubmitResult(true, null, command.RequestId);
        }

        bool handled = ingress.Handle(
            0,
            CommandPayload(requestId: -1, clientSeq: 0, verb: (byte)CommandVerb.Discard),
            0,
            null,
            Submit,
            out string? closeReason,
            out _);

        Assert.False(handled);
        Assert.Equal("decision-id-negative", closeReason);
        Assert.Equal(0, calls);

        // 符号校验先于大厅分派（F1）：verb 7 也是 Command 帧，负 decisionId 必须断开且不进大厅。
        bool lobbyCalled = false;
        bool lobbyVerb7 = ingress.Handle(
            0,
            CommandPayload(requestId: -1, clientSeq: 0, verb: LobbyVerbs.Ready),
            0,
            (_, _) =>
            {
                lobbyCalled = true;
                return true;
            },
            Submit,
            out string? lobbyVerb7Close,
            out _);

        Assert.False(lobbyVerb7);
        Assert.Equal("decision-id-negative", lobbyVerb7Close);
        Assert.False(lobbyCalled);
        Assert.Equal(0, calls);

        // 对照：verb 7 的正常值仍由大厅消费、不进 Submit（「大厅先行于 Submit」不变）。
        bool handledByLobby = ingress.Handle(
            0,
            CommandPayload(requestId: 0, clientSeq: 0, verb: LobbyVerbs.Ready),
            0,
            (verb, _) => verb == LobbyVerbs.Ready,
            Submit,
            out string? lobbyCloseReason,
            out SubmitResult lobbyResult);

        Assert.True(handledByLobby);
        Assert.Null(lobbyCloseReason);
        Assert.True(lobbyResult.Accepted);
        Assert.Equal(0, calls);

        // 对照：verb 6 同样由大厅消费、0 次 Submit（F6 的 verb 范围判定不得把 6 当未知 verb）。
        bool handledByStart = ingress.Handle(
            0,
            CommandPayload(requestId: 0, clientSeq: 1, verb: LobbyVerbs.Start),
            0,
            (verb, _) => verb == LobbyVerbs.Start,
            Submit,
            out string? startCloseReason,
            out SubmitResult startResult);

        Assert.True(handledByStart);
        Assert.Null(startCloseReason);
        Assert.True(startResult.Accepted);
        Assert.Equal(0, calls);
        Assert.Equal(0, ingress.AppliedCount);
    }

    [Fact]
    public void NegativeClientSeq_ClosesWithoutSubmit()
    {
        CommandIngress ingress = new();
        int calls = 0;

        SubmitResult Submit(in GameCommand command)
        {
            calls++;
            return new SubmitResult(true, null, command.RequestId);
        }

        bool handled = ingress.Handle(
            3,
            CommandPayload(requestId: 0, clientSeq: -5, verb: (byte)CommandVerb.Pass),
            0,
            null,
            Submit,
            out string? closeReason,
            out _);

        Assert.False(handled);
        Assert.Equal("client-seq-negative", closeReason);
        Assert.Equal(0, calls);

        // 符号校验先于大厅分派（F1）：verb 7 也不能绕过 clientSeq 负值断开。
        bool lobbyCalled = false;
        bool lobbyVerb7 = ingress.Handle(
            3,
            CommandPayload(requestId: 0, clientSeq: -1, verb: LobbyVerbs.Ready),
            0,
            (_, _) =>
            {
                lobbyCalled = true;
                return true;
            },
            Submit,
            out string? lobbyVerb7Close,
            out _);

        Assert.False(lobbyVerb7);
        Assert.Equal("client-seq-negative", lobbyVerb7Close);
        Assert.False(lobbyCalled);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void MalformedCommandPayload_ClosesAsBadFrame()
    {
        CommandIngress ingress = new();
        int calls = 0;

        bool handled = ingress.Handle(
            0,
            new byte[FrameCodec.HeaderBytes + 20],
            0,
            null,
            (in GameCommand _) =>
            {
                calls++;
                return new SubmitResult(true, null, 0);
            },
            out string? closeReason,
            out _);

        Assert.False(handled);
        Assert.Equal("malformed-command", closeReason);
        Assert.Equal(0, calls);

        // verb 范围（F6）：0 与 8 是未定义值，属坏帧级违规——范围判定早于大厅分派，断开、0 次 Submit。
        foreach (byte unknownVerb in new byte[] { 0, 8 })
        {
            bool lobbyCalled = false;
            bool unknownHandled = ingress.Handle(
                0,
                CommandPayload(requestId: 0, clientSeq: 0, verb: unknownVerb),
                0,
                (_, _) =>
                {
                    lobbyCalled = true;
                    return true;
                },
                (in GameCommand _) =>
                {
                    calls++;
                    return new SubmitResult(true, null, 0);
                },
                out string? unknownCloseReason,
                out _);

            Assert.False(unknownHandled);
            Assert.Equal("unknown-verb", unknownCloseReason);
            Assert.False(lobbyCalled);
        }

        Assert.Equal(0, calls);
    }

    [Fact]
    public void SpectatorCommand_IsClosedEvenWhenLobbyConsumesTheVerb()
    {
        CommandIngress ingress = new();
        int calls = 0;
        CommandSubmitter submit = (in GameCommand _) =>
        {
            calls++;
            return new SubmitResult(true, null, 0);
        };

        // 观战发普通命令：大厅不消费，座位复核仍断开。
        Assert.False(ingress.Handle(
            TcpSessionHost.UnboundSeat,
            CommandPayload(requestId: 0, clientSeq: 0, verb: (byte)CommandVerb.Discard),
            0,
            (_, _) => false,
            submit,
            out string? closeReason,
            out _));
        Assert.Equal("seat-not-bound", closeReason);

        // 观战发大厅命令（verb 7）：大厅先消费，命令入站仍按 T-2 §6 断开且不提交。
        bool lobbySawReady = false;
        Assert.False(ingress.Handle(
            TcpSessionHost.UnboundSeat,
            CommandPayload(requestId: 0, clientSeq: 1, verb: LobbyVerbs.Ready),
            0,
            (verb, _) =>
            {
                lobbySawReady = verb == LobbyVerbs.Ready;
                return true;
            },
            submit,
            out string? lobbyCloseReason,
            out _));

        Assert.True(lobbySawReady);
        Assert.Equal("seat-not-bound", lobbyCloseReason);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Handle_LobbyCommandWithSlotFilter_ForwardsSlotField()
    {
        CommandIngress ingress = new();
        byte capturedVerb = 0;
        byte capturedSeat = 0;
        ushort capturedSlot = 0;
        int submitCalls = 0;

        SubmitResult Submit(in GameCommand _)
        {
            submitCalls++;
            return new SubmitResult(true, null, 0);
        }

        bool handled = ingress.HandleWithSlot(
            2,
            CommandPayload(requestId: 0, clientSeq: 3, verb: LobbyVerbs.Ready, slot: LobbyVerbs.ReadySlotCancel),
            0,
            (verb, seat, slot) =>
            {
                capturedVerb = verb;
                capturedSeat = seat;
                capturedSlot = slot;
                return verb == LobbyVerbs.Ready;
            },
            Submit,
            out string? closeReason,
            out SubmitResult result);

        Assert.True(handled);
        Assert.Null(closeReason);
        Assert.True(result.Accepted);
        Assert.Equal(LobbyVerbs.Ready, capturedVerb);
        Assert.Equal((byte)2, capturedSeat);
        Assert.Equal(LobbyVerbs.ReadySlotCancel, capturedSlot);
        Assert.Equal(0, submitCalls);
    }

    /// <summary>写出完整 Command 帧后切出 payload，保证入站看到的是线上字节。</summary>
    private static byte[] CommandPayload(long requestId, long clientSeq, byte verb, ushort slot = 0, ushort cardId = 0)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + 21];
        int length = FrameCodec.WriteCommand(frame, new CommandMessage(requestId, clientSeq, verb, slot, cardId));
        return frame[FrameCodec.HeaderBytes..length];
    }
}
