using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopCanvas;

internal sealed class PanChord : IDisposable
{
    internal enum ReplayAction { Down, Up, Click }

    private sealed class ReplayPress(MouseButtons button, nint target)
    {
        internal MouseButtons Button { get; } = button;
        internal nint Target { get; } = target;
        internal bool DownSent { get; set; }
    }

    private const int CombineMilliseconds = 100;
    private readonly Func<Point, MouseButtons, nint> targetAt;
    private readonly Func<MouseButtons, ReplayAction, uint> replay;
    private readonly Action<Action> post;
    private readonly Func<Point, nint> rootAt;
    private readonly Func<Point> cursorPosition;
    private readonly Action<Point> start;
    private readonly Action<Point> move;
    private readonly Action<Point> finish;
    private readonly Action replayFailed;
    private readonly Func<bool, Point, bool>? handleCaptionButton;
    private readonly Native.MouseHook callback;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = CombineMilliseconds };
    private readonly Queue<(ReplayPress Press, ReplayAction Action)> replayQueue = new();
    private readonly Dictionary<MouseButtons, ReplayPress> deferredPresses = new();
    private (MouseButtons Button, Point Point, nint Target, long Time)? pending;
    private MouseButtons passed;
    private MouseButtons swallowed;
    private bool dragging;
    private bool disabled;
    private bool disposed;
    private bool replayPosted;
    private bool draining;
    private int hookDepth;
    private nint hook;

    internal PanChord(Func<Point, MouseButtons, nint> targetAt, Func<MouseButtons, ReplayAction, uint> replay,
        Action<Action> post, Action<Point> start, Action<Point> move, Action<Point> finish, Action replayFailed,
        Func<bool, Point, bool>? handleCaptionButton = null, Func<Point, nint>? rootAt = null,
        Func<Point>? cursorPosition = null)
    {
        this.targetAt = targetAt;
        this.replay = replay;
        this.post = post;
        this.rootAt = rootAt ?? Native.RootWindowAt;
        this.cursorPosition = cursorPosition ?? (() => Cursor.Position);
        this.start = start;
        this.move = move;
        this.finish = finish;
        this.replayFailed = replayFailed;
        this.handleCaptionButton = handleCaptionButton;
        callback = OnMouse;
        timer.Tick += (_, _) => ReleasePending(this.cursorPosition(), false);
    }

    internal bool Installed => hook != 0;

    internal void Install() => hook = Native.InstallMouseHook(callback);

    private nint OnMouse(int code, nuint message, nint data)
    {
        hookDepth++;
        try
        {
            if (code == 0 && (Marshal.ReadInt32(data, 12) & 1) == 0) // LLMHF_INJECTED
            {
                Point point = new(Marshal.ReadInt32(data), Marshal.ReadInt32(data, sizeof(int)));
                if (Handle((uint)message, point))
                    return 1;
            }
            return Native.CallNextHookEx(hook, code, message, data);
        }
        finally
        {
            hookDepth--;
            PostReplay();
        }
    }

    internal bool Handle(uint message, Point point)
    {
        if (disposed)
            return false;
        if (message == 0x0200) // WM_MOUSEMOVE
        {
            if (dragging)
                move(point);
            else if (pending is { } first)
            {
                Size threshold = SystemInformation.DragSize;
                if (Math.Abs(point.X - first.Point.X) > threshold.Width / 2 ||
                    Math.Abs(point.Y - first.Point.Y) > threshold.Height / 2)
                    ReleasePending(point, false);
            }
            return false;
        }

        MouseButtons button = message switch
        {
            0x0201 or 0x0202 => MouseButtons.Left,
            0x0204 or 0x0205 => MouseButtons.Right,
            _ => MouseButtons.None,
        };
        if (button == MouseButtons.None)
            return false;
        bool down = message is 0x0201 or 0x0204;

        if (swallowed != MouseButtons.None)
        {
            if (down)
                swallowed |= button;
            else
            {
                swallowed &= ~button;
                if (dragging)
                {
                    dragging = false;
                    finish(point);
                }
            }
            return true;
        }

        if (down && deferredPresses.ContainsKey(button))
            return true;
        if (!down && deferredPresses.Remove(button, out ReplayPress? deferred))
        {
            passed &= ~button;
            EnqueueReplay(deferred, ReplayAction.Up);
            return true;
        }

        if (button == MouseButtons.Left && handleCaptionButton?.Invoke(down, point) == true)
            return true;

        if (!down)
        {
            if (pending?.Button == button)
            {
                ReleasePending(point, true);
                return true;
            }
            passed &= ~button;
            return false;
        }

        if (pending is { } waiting)
        {
            if (waiting.Button == button)
                return true;
            if (Stopwatch.GetElapsedTime(waiting.Time).TotalMilliseconds <= CombineMilliseconds &&
                targetAt(point, waiting.Button) == waiting.Target)
            {
                timer.Stop();
                pending = null;
                swallowed = waiting.Button | button;
                dragging = true;
                start(point);
                return true;
            }
            ReleasePending(point, false);
        }

        nint target = !disabled && passed == MouseButtons.None ? targetAt(point, button) : 0;
        if (target != 0)
        {
            pending = (button, point, target, Stopwatch.GetTimestamp());
            timer.Start();
            return true;
        }

        passed |= button;
        if (!disabled && deferredPresses.Count != 0)
        {
            nint root = rootAt(point);
            if (deferredPresses.Values.Any(press => press.Target == root))
            {
                DeferDown(button, root);
                return true;
            }
        }
        return false;
    }

    private void ReleasePending(Point point, bool includeUp)
    {
        timer.Stop();
        if (pending is not { } first)
            return;
        pending = null;
        if (!includeUp)
            passed |= first.Button;
        if (rootAt(point) != first.Target)
            return;
        if (includeUp)
            EnqueueReplay(new ReplayPress(first.Button, first.Target), ReplayAction.Click);
        else
            DeferDown(first.Button, first.Target);
    }

    private void DeferDown(MouseButtons button, nint target)
    {
        ReplayPress press = new(button, target);
        deferredPresses.Add(button, press);
        EnqueueReplay(press, ReplayAction.Down);
    }

    private void EnqueueReplay(ReplayPress press, ReplayAction action)
    {
        replayQueue.Enqueue((press, action));
        PostReplay();
    }

    private void PostReplay()
    {
        if (disposed || draining || replayPosted || hookDepth != 0 || replayQueue.Count == 0)
            return;
        replayPosted = true;
        post(DrainReplays);
    }

    private void DrainReplays()
    {
        replayPosted = false;
        if (disposed || draining || hookDepth != 0)
            return;
        draining = true;
        try
        {
            while (replayQueue.TryDequeue(out var next))
            {
                ReplayPress press = next.Press;
                if (next.Action == ReplayAction.Up)
                {
                    ReleaseSentDown(press);
                    continue;
                }

                if (!disposed && !disabled && rootAt(cursorPosition()) == press.Target)
                {
                    uint sent = replay(press.Button, next.Action);
                    press.DownSent = sent == 1;
                    if (next.Action == ReplayAction.Click && press.DownSent)
                        ReleaseSentDown(press);
                    else if (sent == 0)
                        DisableAfterFailure();
                }

                if (deferredPresses.GetValueOrDefault(press.Button) == press)
                    deferredPresses.Remove(press.Button);
            }
        }
        finally
        {
            draining = false;
        }
    }

    private void ReleaseSentDown(ReplayPress press)
    {
        if (!press.DownSent)
            return;
        press.DownSent = false;
        if (replay(press.Button, ReplayAction.Up) == 0 && replay(press.Button, ReplayAction.Up) == 0)
            DisableAfterFailure();
    }

    private void DisableAfterFailure()
    {
        if (disabled)
            return;
        disabled = true;
        replayFailed();
    }

    public void Dispose()
    {
        disposed = true;
        pending = null;
        if (hook != 0)
        {
            Native.UnhookWindowsHookEx(hook);
            hook = 0;
        }
        timer.Dispose();
        deferredPresses.Clear();
        // A drain in progress must still deliver releases for any presses it already sent.
        if (!draining)
            replayQueue.Clear();
    }
}
