using Godot;

namespace Mahjong.Client.Input;

/// <summary>
/// 点击路由：每帧由 Render 重新登记可见控件，实测命中用控件全局矩形。
/// Down 与 Up 命中同一控件才触发一次点击回调；向上滑动超过阈值触发上滑回调。
/// 后登记（更上层）的控件优先命中。
/// </summary>
public sealed class ClickRouter
{
    private const float SwipeMoveThresholdPixels = 55f;
    private const float SwipeUpThresholdPixels = 40f;

    private readonly List<Control> _targets = [];
    private readonly List<Action> _callbacks = [];
    private readonly List<Action?> _swipeUpCallbacks = [];
    private readonly Dictionary<int, Control?> _downTargets = [];
    private readonly Dictionary<int, Vector2> _downPositions = [];
    private readonly HashSet<int> _swipeConsumed = [];

    /// <summary>指针在未登记的空白区域按下并抬起时触发。</summary>
    public event Action? EmptyClicked;

    /// <summary>登记一个可点击控件与回调；同一帧内重复登记以最后一次为准（命中后取最早登记项）。</summary>
    /// <param name="target">命中判定用的控件。</param>
    /// <param name="onClick">Down/Up 命中同一控件时调用一次。</param>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> 或 <paramref name="onClick"/> 为 null。</exception>
    public void Register(Control target, Action onClick) => Register(target, onClick, onSwipeUp: null);

    /// <summary>登记一个可点击且可选支持向上滑动的控件与回调。</summary>
    /// <param name="target">命中判定用的控件。</param>
    /// <param name="onClick">Down/Up 命中同一控件时调用一次。</param>
    /// <param name="onSwipeUp">从该控件按下后向上滑动超过阈值时调用一次。</param>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> 或 <paramref name="onClick"/> 为 null。</exception>
    public void Register(Control target, Action onClick, Action? onSwipeUp)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(onClick);
        _targets.Add(target);
        _callbacks.Add(onClick);
        _swipeUpCallbacks.Add(onSwipeUp);
    }

    /// <summary>开始新一帧：清空上一帧的登记；Down 记录跨帧保留。</summary>
    public void BeginFrame()
    {
        _targets.Clear();
        _callbacks.Clear();
        _swipeUpCallbacks.Clear();
    }

    /// <summary>喂入一个指针事件：Down 记起点控件与坐标；Move/Up 支持上滑；Up 同控件触发点击。</summary>
    /// <param name="pointerEvent">指针事件。</param>
    public void Feed(PointerEvent pointerEvent)
    {
        switch (pointerEvent.Phase)
        {
            case PointerPhase.Down:
                _downTargets[pointerEvent.Index] = HitTest(pointerEvent.Position);
                _downPositions[pointerEvent.Index] = pointerEvent.Position;
                _swipeConsumed.Remove(pointerEvent.Index);
                break;
            case PointerPhase.Move:
                if (_swipeConsumed.Contains(pointerEvent.Index)
                    || !_downTargets.TryGetValue(pointerEvent.Index, out Control? moveTarget)
                    || moveTarget is null
                    || !_downPositions.TryGetValue(pointerEvent.Index, out Vector2 moveStart))
                {
                    return;
                }

                Vector2 moveDelta = pointerEvent.Position - moveStart;
                if (moveDelta.Y <= -SwipeMoveThresholdPixels && MathF.Abs(moveDelta.Y) > MathF.Abs(moveDelta.X))
                {
                    int swipeIndex = _targets.IndexOf(moveTarget);
                    if (swipeIndex >= 0 && _swipeUpCallbacks[swipeIndex] is { } onSwipeMove)
                    {
                        _swipeConsumed.Add(pointerEvent.Index);
                        onSwipeMove();
                    }
                }

                break;
            case PointerPhase.Up:
                bool hadTarget = _downTargets.Remove(pointerEvent.Index, out Control? downTarget);
                bool hadPos = _downPositions.Remove(pointerEvent.Index, out Vector2 downPos);
                bool wasConsumed = _swipeConsumed.Remove(pointerEvent.Index);
                if (wasConsumed || !hadTarget)
                {
                    return;
                }

                if (downTarget is null)
                {
                    if (HitTest(pointerEvent.Position) is null)
                    {
                        EmptyClicked?.Invoke();
                    }

                    return;
                }

                if (hadPos)
                {
                    Vector2 upDelta = pointerEvent.Position - downPos;
                    if (upDelta.Y <= -SwipeUpThresholdPixels && MathF.Abs(upDelta.Y) > MathF.Abs(upDelta.X))
                    {
                        int swipeIndex = _targets.IndexOf(downTarget);
                        if (swipeIndex >= 0 && _swipeUpCallbacks[swipeIndex] is { } onSwipeUp)
                        {
                            onSwipeUp();
                            return;
                        }
                    }
                }

                Control? upTarget = HitTest(pointerEvent.Position);
                if (upTarget is null || !ReferenceEquals(upTarget, downTarget))
                {
                    return;
                }

                int index = _targets.IndexOf(upTarget);
                if (index >= 0)
                {
                    _callbacks[index]();
                }

                break;
            default:
                break;
        }
    }

    /// <summary>从后往前命中（后登记=更上层）；不可见或已释放的控件跳过。</summary>
    private Control? HitTest(Vector2 position)
    {
        for (int index = _targets.Count - 1; index >= 0; index--)
        {
            Control target = _targets[index];
            if (!GodotObject.IsInstanceValid(target) || !target.IsVisibleInTree())
            {
                continue;
            }

            if (target.GetGlobalRect().HasPoint(position))
            {
                return target;
            }
        }

        return null;
    }
}
