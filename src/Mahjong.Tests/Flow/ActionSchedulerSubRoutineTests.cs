using Mahjong.Core.Flow;
using Xunit;

namespace Mahjong.Tests.Flow;

/// <summary>
/// ActionState.Run 线性子协程栈契约：多层嵌套与阻塞恢复、与 AddChild/AbortParents 的层级正交、
/// Complete/中断时自顶向下 Dispose 一次以及步数上限保护。
/// </summary>
public sealed class ActionSchedulerSubRoutineTests
{
    [Fact]
    public void Run_NestedSubRoutinesWithWaits_ExecuteInExactLinearOrder()
    {
        var trace = new List<string>();
        bool gate = false;
        var scheduler = new ActionScheduler(NullRegistry.Instance);
        GameAction root = scheduler.CreateAction("Root", Outer());
        scheduler.Start(root);

        scheduler.Step(1);
        Assert.Equal(["outer:before", "mid:before", "inner:before"], trace);

        scheduler.Step(2);
        Assert.Equal(["outer:before", "mid:before", "inner:before"], trace);

        scheduler.Step(3);
        Assert.Equal(["outer:before", "mid:before", "inner:before", "inner:after", "mid:wait"], trace);

        gate = true;
        scheduler.Step(4);
        Assert.Equal(
            ["outer:before", "mid:before", "inner:before", "inner:after", "mid:wait", "mid:after", "outer:after"],
            trace);
        Assert.False(scheduler.IsRunning);

        IEnumerator<ActionState> Outer()
        {
            trace.Add("outer:before");
            yield return ActionState.Run(Mid());
            trace.Add("outer:after");
        }

        IEnumerator<ActionState> Mid()
        {
            trace.Add("mid:before");
            yield return ActionState.Run(Inner());
            trace.Add("mid:wait");
            yield return ActionState.WaitUntil(() => gate);
            trace.Add("mid:after");
        }

        IEnumerator<ActionState> Inner()
        {
            trace.Add("inner:before");
            yield return ActionState.WaitTicks(2);
            trace.Add("inner:after");
        }
    }

    [Fact]
    public void Run_DoesNotChangeTreeDepthForAbortParents()
    {
        var trace = new List<string>();
        var scheduler = new ActionScheduler(NullRegistry.Instance);

        GameAction? rootRef = null;
        GameAction child = scheduler.CreateAction("Child", ChildOuter());
        GameAction root = scheduler.CreateAction("Root", RootRoutine());
        rootRef = root;
        scheduler.Start(root);

        scheduler.Step(1);
        Assert.Equal(["root:before", "child:outer", "child:inner:abort", "child:inner:after", "child:outer:after"], trace);
        Assert.False(scheduler.IsRunning);

        IEnumerator<ActionState> RootRoutine()
        {
            trace.Add("root:before");
            rootRef!.AddChild(child);
            yield return ActionState.Continue;
            trace.Add("root:should-not-run");
        }

        IEnumerator<ActionState> ChildOuter()
        {
            trace.Add("child:outer");
            yield return ActionState.Run(ChildInner());
            trace.Add("child:outer:after");
        }

        IEnumerator<ActionState> ChildInner()
        {
            trace.Add("child:inner:abort");
            // Run 不建新 GameAction 节点，AbortParents(1) 仍精准中断 Root，不中断 Child 自身
            yield return ActionState.AbortParents(1);
            trace.Add("child:inner:after");
        }
    }

    [Fact]
    public void Run_CompleteDisposesAllStackedSubRoutinesTopDownOnce()
    {
        var disposed = new List<string>();
        var scheduler = new ActionScheduler(NullRegistry.Instance);
        GameAction root = scheduler.CreateAction("Root", Outer());
        scheduler.Start(root);

        scheduler.Step(1);

        Assert.False(scheduler.IsRunning);
        Assert.Equal("done", scheduler.Result);
        Assert.Equal(["inner", "mid", "outer"], disposed);

        IEnumerator<ActionState> Outer()
        {
            try
            {
                yield return ActionState.Run(Mid());
            }
            finally
            {
                disposed.Add("outer");
            }
        }

        IEnumerator<ActionState> Mid()
        {
            try
            {
                yield return ActionState.Run(Inner());
            }
            finally
            {
                disposed.Add("mid");
            }
        }

        IEnumerator<ActionState> Inner()
        {
            try
            {
                yield return ActionState.Complete("done");
            }
            finally
            {
                disposed.Add("inner");
            }
        }
    }

    [Fact]
    public void Run_InfiniteSubRoutineLoop_HitsMaxStepsPerTickGuard()
    {
        var scheduler = new ActionScheduler(NullRegistry.Instance, maxStepsPerTick: 20);
        GameAction root = scheduler.CreateAction("Infinite", Loop());
        scheduler.Start(root);

        Assert.Throws<InvalidOperationException>(() => scheduler.Step(1));

        static IEnumerator<ActionState> Loop()
        {
            while (true)
            {
                yield return ActionState.Run(StepOnce());
            }
        }

        static IEnumerator<ActionState> StepOnce()
        {
            yield return ActionState.Continue;
        }
    }

    private sealed class NullRegistry : IRequestRegistry
    {
        public static NullRegistry Instance { get; } = new();

        public void BeginTick(long tick)
        {
        }

        public bool TryConsume(long requestId, out RequestOutcome outcome)
        {
            outcome = default;
            return false;
        }
    }
}
