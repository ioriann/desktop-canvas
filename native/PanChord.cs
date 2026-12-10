using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopCanvas;

internal sealed class PanChord : IDisposable
{
    private const int CombineMilliseconds = 100;
    private readonly Func<Point, MouseButtons, nint> targetAt;
    private readonly Func<MouseButtons, bool, bool, bool> replay;
    private readonly Action<Action> post;
    private readonly Func<Point, nint> rootAt;
    private readonly Action<Point> start;
    private readonly Action<Point> move;
    private readonly Action<Point> finish;
    private readonly Action replayFailed;
    private readonly Func<bool, Point, bool>? handleCaptionButton;
    private readonly Native.MouseHook callback;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = CombineMilliseconds };
    private (MouseButtons Button, Point Point, nint Target, long Time)? pending;
    private MouseButtons passed;
    private MouseButtons swallowed;
    private readonly Queue<(MouseButtons Button, bool Down, bool Up, nint Target)> replays = new();
    private MouseButtons deferredButtons;
    private nint replayTarget;
    private bool replaying;
    private bool disposed;
    private bool dragging;
    private bool disabled;
    private nint hook;

    internal PanChord(Func<Point, MouseButtons, nint> targetAt, Func<MouseButtons, bool, bool, bool> replay,
        Action<Action> post, Action<Point> start, Action<Point> move, Action<Point> finish, Action replayFailed,
        Func<bool, Point, bool>? handleCaptionButton = null, Func<Point, nint>? rootAt = null)
    {
        this.targetAt = targetAt;
        this.replay = replay;
        this.post = post;
        this.rootAt = rootAt ?? Native.RootWindowAt;
        this.start = start;
        this.move = move;
        this.finish = finish;
        this.replayFailed = replayFailed;
        this.handleCaptionButton = handleCaptionButton;
        callback = OnMouse;
        timer.Tick += (_, _) => ReleasePending(Cursor.Position, false);
    }

    internal bool Installed => hook != 0;

    internal void Install() => hook = Native.InstallMouseHook(callback);

    private nint OnMouse(int code, nuint message, nint data)
    {
        if (code == 0 && (Marshal.ReadInt32(data, 12) & 1) == 0) // LLMHF_INJECTED
        {
            Point point = new(Marshal.ReadInt32(data), Marshal.ReadInt32(data, sizeof(int)));
            if (Handle((uint)message, point))
                return 1;
        }
        return Native.CallNextHookEx(hook, code, message, data);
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

        if (button == MouseButtons.Left && handleCaptionButton?.Invoke(down, point) == true)
            return true;

        if (!down)
        {
            if ((deferredButtons & button) != 0)
            {
                deferredButtons &= ~button;
                passed &= ~button;
                QueueReplay(button, down: false, up: true, replayTarget);
                return true;
            }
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

        if (replaying || replays.Count != 0)
        {
            passed |= button;
            if (disabled || rootAt(point) != replayTarget)
                return false;
            deferredButtons |= button;
            QueueReplay(button, down: true, up: false, replayTarget);
            return true;
        }

        nint target = !disabled && passed == MouseButtons.None ? targetAt(point, button) : 0;
        if (target != 0)
        {
            pending = (button, point, target, Stopwatch.GetTimestamp());
            timer.Start();
            return true;
        }
        passed |= button;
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
        if (!includeUp)
            deferredButtons |= first.Button;
        replayTarget = first.Target;
        QueueReplay(first.Button, down: true, up: includeUp, first.Target);
    }

    private void QueueReplay(MouseButtons button, bool down, bool up, nint target)
    {
        bool postReplay = !replaying && replays.Count == 0;
        replays.Enqueue((button, down, up, target));
        if (postReplay)
            post(FlushReplays);
    }

    private void FlushReplays()
    {
        if (disposed || replaying)
            return;
        replaying = true;
        MouseButtons sentDown = MouseButtons.None;
        try
        {
            while (!disposed && replays.TryDequeue(out var next))
            {
                if (next.Down && rootAt(Cursor.Position) != next.Target)
                    continue;
                if (!next.Down && (sentDown & next.Button) == 0)
                    continue;
                if (!replay(next.Button, next.Down, next.Up))
                {
                    disabled = true;
                    replayFailed();
                    continue;
                }
                if (next.Up)
                    sentDown &= ~next.Button;
                else
                    sentDown |= next.Button;
            }
        }
        finally
        {
            if (disposed)
            {
                // Closing can discard an up that arrived while an injected down was in flight.
                MouseButtons released = sentDown & ~deferredButtons;
                if ((released & MouseButtons.Left) != 0)
                    replay(MouseButtons.Left, false, true);
                if ((released & MouseButtons.Right) != 0)
                    replay(MouseButtons.Right, false, true);
            }
            replaying = false;
            deferredButtons = MouseButtons.None;
            replayTarget = 0;
        }
    }

    public void Dispose()
    {
        disposed = true;
        replays.Clear();
        if (hook != 0)
        {
            Native.UnhookWindowsHookEx(hook);
            hook = 0;
        }
        timer.Dispose();
    }
}
