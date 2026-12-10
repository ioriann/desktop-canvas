using System.Runtime.InteropServices;

namespace DesktopCanvas;

internal sealed class RealWindowCanvas : Form
{
    private const float MinimumScale = .5f;
    private const int PanUpdateInterval = 16;
    private const int ZoomUpdateInterval = 48;
    internal const string DefaultHomeFront = "after-z";

    internal sealed record Options(bool RespectWindowLimits = false, bool KeepWindowSize = false,
        string HomeFront = DefaultHomeFront, bool ShowStatusBar = true);

    private sealed class Window(Native.Candidate target, Native.Placement original, RectangleF world, Rectangle actual)
    {
        internal Native.Candidate Target { get; } = target;
        internal Native.Placement Original { get; } = original;
        internal RectangleF World { get; set; } = world;
        internal Rectangle? Actual { get; set; } = actual;
        internal Rectangle LastNormal { get; set; } = actual;
        internal Size SmallestNormal { get; set; }
        internal Size ObservedMaximum { get; set; }
        internal uint MeasurementDpi { get; set; }
        internal bool NeedsPlacement { get; set; }
        internal bool IsOversized { get; set; }
    }

    private readonly Rectangle normalArea;
    private Rectangle workArea;
    private readonly Options options;
    private readonly CanvasBackdrop? wallpaper;
    private readonly MiniMap miniMap;
    private readonly StatusBar statusBar;
    private readonly Action<string>? statusTrace;
    private readonly string homePath;
    private readonly Dictionary<uint, Icon?> icons = [];
    private readonly HashSet<nint> chordTargets = [];
    private readonly int? ownIntegrity = Native.ReadMouseIntegrity((uint)Environment.ProcessId);
    private readonly ContextMenuStrip menu = new();
    private readonly NotifyIcon tray;
    private readonly System.Windows.Forms.Timer layoutTimer = new() { Interval = 250 };
    private readonly System.Windows.Forms.Timer viewTimer = new() { Interval = PanUpdateInterval };
    private readonly List<Window> windows = [];
    private readonly Queue<string> homeFrontLog = new();
    private int homeFrontSequence;
    private readonly Native.WindowEvent windowEvent;
    private readonly Native.WindowEvent foregroundEvent;
    private readonly ImmersiveLayout? immersive;
    private readonly Func<nint, bool, bool> markFullscreen;
    private ImmersiveLayer? immersiveLayer;
    private nint foregroundHook;
    private enum ForegroundKind { Workspace, Canvas, AoD, External }
    private ForegroundKind foregroundKind;
    private nint foregroundAoD;
    private bool fullscreenMarked;
    private Rectangle worldBounds;
    private Viewport view = Viewport.Home;
    private HomePosition? home;
    private (Point Origin, Viewport Initial)? pan;
    private PanChord? panChord;
    private (Native.Candidate Target, Native.Region Button)? restoreCaptionPress;
    private (Point Origin, Viewport Initial)? chordPan;
    private Viewport? pendingView;
    private (Window Window, Rectangle Before)? manualEdit;
    private nint moveSizeHook;
    private ChromeZoomFeed? chromeZoom;
    private bool closing;

    internal RealWindowCanvas(Rectangle workArea, IReadOnlyList<Native.Candidate> targets, Options? options = null,
        string? homePath = null, ImmersiveLayout? immersive = null, Func<nint, bool, bool>? markFullscreen = null,
        CanvasBackdrop? backdrop = null, Action<string>? statusTrace = null, StatusBar.Services? statusServices = null)
    {
        this.workArea = workArea;
        normalArea = workArea;
        this.immersive = immersive;
        this.markFullscreen = markFullscreen ?? ImmersiveLayout.MarkFullscreen;
        this.options = options ?? new();
        this.statusTrace = statusTrace;
        this.homePath = homePath ?? HomePosition.DefaultPath;
        home = HomePosition.Load(this.homePath);
        windowEvent = OnWindowEvent;
        foregroundEvent = (_, _, _, _, _, _, _) => RefreshWorkspaceForeground(Native.GetForegroundWindow());
        Text = $"DCA {Program.BuildVersion} — 実ウィンドウ";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = workArea;
        DoubleBuffered = true;
        BackColor = SystemColors.Desktop;
        wallpaper = backdrop ?? CanvasBackdrop.Load(workArea.Size);
        miniMap = new(workArea, Jump, ConfirmExit, this.options.KeepWindowSize ? "実窓サイズ固定" : null,
            FrameSelection, ZoomFromMap, GoHome, SaveHome, PanFromMap, HandleHomeMenuStage,
            immersive.HasValue ? DisableImmersive : null, ShowAddWindows) { TopMost = true };
        foreach (Native.Candidate target in targets)
            RegisterWindow(target);
        RefreshMap();
        menu.Items.Add("DCA を前面に表示", null, (_, _) => RunHomeFront("通知領域", ReturnToCanvas));
        menu.Items.Add("家ボタンの前面表示を診断", null, (_, _) => ShowTextReport("家ボタンの前面表示", DescribeHomeFront()));
        menu.Items.Add("表示位置を戻す", null, (_, _) =>
        {
            ReturnToCanvas();
            pendingView = null;
            MoveCanvas(StartingView);
        });
        menu.Items.Add("AoDの寸法を確認", null, (_, _) => ShowDimensions());
        menu.Items.Add("終了して窓位置を復元", null, (_, _) => Close());
        statusBar = new(menu, statusTrace, statusServices);
        tray = new() { Icon = SystemIcons.Application, Text = "Desktop Canvas", ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => ReturnToCanvas();
        layoutTimer.Tick += (_, _) =>
        {
            if (pan is null && chordPan is null)
                SyncLayout();
            if (foregroundHook == 0)
                RefreshWorkspaceForeground(Native.GetForegroundWindow());
            else
                UpdateWorkspaceChrome();
        };
        viewTimer.Tick += (_, _) => FlushView(paintPanImmediately: true);
    }

    internal int WindowCount => windows.Count;
    internal Viewport CurrentView => view;
    internal PanChord? PanChordInput => panChord;

    private bool RegisterWindow(Native.Candidate target, bool adding = false)
    {
        nint handle = target.Handle;
        if (windows.Any(window => window.Target.Handle == handle) ||
            !Native.IsTarget(target) || !IsVisible(handle) ||
            !Native.TryPlacement(handle, out Native.Placement placement) ||
            !Native.GetWindowRect(handle, out Native.Rect bounds) ||
            (adding && (Native.IsZoomed(handle) || !bounds.Bounds.IntersectsWith(workArea))))
            return false;

        windows.Add(new Window(target, placement, ToWorld(bounds.Bounds), bounds.Bounds));
        if (!icons.ContainsKey(target.ProcessId))
            icons.Add(target.ProcessId, ReadIcon(target.ProcessId));
        if (target.ProcessId == Environment.ProcessId || (ownIntegrity is { } own &&
            Native.ReadMouseIntegrity(target.ProcessId) is { } other && other <= own))
            chordTargets.Add(handle);
        return true;
    }

    private void ShowAddWindows()
    {
        FlushView();
        PruneClosedWindows();
        using Program.WindowPicker picker = new(workArea, thumbnailMode: false,
            windows.Select(window => window.Target.Handle).ToHashSet());
        if (picker.ShowDialog(this) != DialogResult.OK || closing)
            return;
        IReadOnlyList<string> failed = AddWindows(picker.SelectedWindows);
        if (failed.Count != 0)
            MessageBox.Show(this, $"次の窓は追加できませんでした。\n{string.Join("\n", failed)}", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    internal IReadOnlyList<string> AddWindows(IReadOnlyList<Native.Candidate> targets)
    {
        FlushView();
        PruneClosedWindows();
        int previousCount = windows.Count;
        List<string> failed = [];
        bool addedChrome = false;
        foreach (Native.Candidate target in targets)
        {
            if (!RegisterWindow(target, adding: true))
                failed.Add(target.Title);
            else if (target.ProcessName == "chrome")
                addedChrome = true;
        }
        if (windows.Count != previousCount)
        {
            RefreshMap();
            RaiseWindows();
        }
        if (addedChrome)
            StartChromeZoom();
        return failed;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        tray.Visible = true;
        miniMap.Show(this);
        statusBar.Place(workArea);
        const uint foreground = 3; // EVENT_SYSTEM_FOREGROUND
        foregroundHook = Native.SetWinEventHook(foreground, foreground, 0, foregroundEvent, 0, 0, 0);
        SyncLayout();
        if (windows.Any(window => window.Target.ProcessName == "chrome"))
            StartChromeZoom();
        RaiseWindows();
        RefreshWorkspaceForeground(Native.GetForegroundWindow(), restoreWindows: false);
        moveSizeHook = Native.SetWinEventHook(Native.MoveSizeStart, Native.MoveSizeEnd, 0, windowEvent, 0, 0, 0);
        if (moveSizeHook == 0)
            tray.ShowBalloonTip(5000, "DCA", "窓の手動移動・リサイズをキャンバスに反映できません。",
                ToolTipIcon.Warning);
        panChord = new(PanChordTargetAt, Native.ReplayPanButton, action => BeginInvoke(action),
            StartChordPan, MoveChordPan, EndChordPan,
            () =>
            {
                if (!closing && IsHandleCreated)
                    BeginInvoke(() =>
                    {
                        if (!closing && !IsDisposed)
                            tray.ShowBalloonTip(4000, "DCA", "通常のクリックを戻せなかったため、同時押しパンを停止しました。", ToolTipIcon.Warning);
                    });
            }, HandleMaximizedCaptionButton);
        panChord.Install();
        if (!panChord.Installed)
            tray.ShowBalloonTip(4000, "DCA", "同時押しパンを有効にできませんでした。", ToolTipIcon.Warning);
        layoutTimer.Start();
        if (immersive is { } layout)
            EnableImmersive(layout);
    }

    protected override void WndProc(ref Message message)
    {
        // Panning exposed canvas behind an AoD does not require activating the background.
        if (message.Msg == 0x0021 && foregroundKind == ForegroundKind.AoD) // WM_MOUSEACTIVATE
        {
            message.Result = 3; // MA_NOACTIVATE
            return;
        }
        base.WndProc(ref message);
        if (message.Msg == 0x0046 && message.LParam != 0 && !closing) // WM_WINDOWPOSCHANGING
            KeepCanvasBehindAoDs(message.LParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition
    {
        internal nint Window, After;
        internal int X, Y, Width, Height;
        internal uint Flags;
    }

    private void KeepCanvasBehindAoDs(nint data)
    {
        WindowPosition position = Marshal.PtrToStructure<WindowPosition>(data);
        if ((position.Flags & Native.PreserveZOrder) != 0 || position.After == 1 || windows.Count == 0)
            return;

        // Windows walks the Z order from front to back. Leave an already-safe insertion point alone.
        nint lowestAoD = 0;
        for (nint window = Native.GetWindow(position.Window, 0); window != 0; window = Native.GetWindow(window, 2))
        {
            if (window == position.After)
                lowestAoD = 0;
            if (windows.Any(candidate => candidate.Target.Handle == window &&
                IsVisible(window) && Native.IsTarget(candidate.Target)))
                lowestAoD = window;
        }
        if (lowestAoD == 0 || position.After == lowestAoD)
            return;

        position.After = lowestAoD;
        Marshal.StructureToPtr(position, data, false);
        statusTrace?.Invoke("canvas kept behind AoD");
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        wallpaper?.Draw(e.Graphics, view, e.ClipRectangle);
    }

    private Viewport StartingView => Viewport.Home.Pan(normalArea.X - workArea.X, normalArea.Y - workArea.Y);

    private void EnableImmersive(ImmersiveLayout layout)
    {
        if (foregroundHook != 0)
        {
            ResizeWorkspace(layout.Screen);
            fullscreenMarked = markFullscreen(Handle, true);
            if (fullscreenMarked)
            {
                immersiveLayer = new ImmersiveLayer(layout.Taskbar, DrawImmersiveLayer);
                UpdateWorkspaceChrome();
                return;
            }
        }
        DisableImmersive();
        tray.ShowBalloonTip(4000, "DCA", "全画面表示を開始できなかったため、通常表示に戻しました。", ToolTipIcon.Warning);
    }

    private void ResizeWorkspace(Rectangle area)
    {
        if (workArea == area)
            return;
        FlushView();
        view = view.Pan(workArea.X - area.X, workArea.Y - area.Y);
        workArea = area;
        Bounds = area;
        statusBar.Place(area);
        SyncLayout();
        RaiseWindows();
        Invalidate();
    }

    private void DrawImmersiveLayer(Graphics graphics, Rectangle screen)
    {
        Rectangle canvas = screen;
        canvas.Offset(-workArea.X, -workArea.Y);
        graphics.Clear(BackColor);
        graphics.TranslateTransform(-canvas.X, -canvas.Y);
        wallpaper?.Draw(graphics, view, canvas);
    }

    internal void RefreshWorkspaceForeground(nint foreground, bool restoreWindows = true)
    {
        if (closing)
            return;
        nint owner = Native.RootOwner(foreground);
        if (foreground == 0 || Native.GetWindowThreadProcessId(foreground, out _) == 0 ||
            statusBar.OwnsPopup(foreground) || statusBar.OwnsPopup(owner) ||
            (miniMap.HomeMenu is { IsHandleCreated: true } popup && foreground == popup.Handle))
        {
            // A menu can briefly take foreground, or foreground can be unset during a handoff.
            statusTrace?.Invoke("foreground transient");
            UpdateWorkspaceChrome();
            return;
        }

        Window? activeAoD = windows.Find(window =>
            (window.Target.Handle == foreground || window.Target.Handle == owner) &&
            Native.IsTarget(window.Target));
        ForegroundKind previous = foregroundKind;
        foregroundKind = foreground == Handle ? ForegroundKind.Canvas :
            activeAoD is not null ? ForegroundKind.AoD :
            owner == Handle ? ForegroundKind.Workspace : ForegroundKind.External;
        foregroundAoD = activeAoD?.Target.Handle ?? 0;
        statusTrace?.Invoke($"foreground {previous} -> {foregroundKind}");
        if (foregroundKind is ForegroundKind.Canvas or ForegroundKind.AoD)
            statusBar.SetInputWindow(foreground);
        if (restoreWindows && previous == ForegroundKind.External && foregroundKind == ForegroundKind.Canvas)
            RaiseWindows();
        UpdateWorkspaceChrome();
    }

    private void UpdateWorkspaceChrome()
    {
        if (closing)
            return;
        bool active = foregroundKind != ForegroundKind.External && !Native.IsIconic(Handle);
        bool show = options.ShowStatusBar && active && (foregroundAoD == 0 || !Native.IsZoomed(foregroundAoD));
        if (show && !statusBar.Visible)
            statusBar.Show(this);
        else if (!show && statusBar.Visible)
            statusBar.Hide();
        if (immersiveLayer is { } layer)
        {
            if (active && !layer.Visible)
                layer.ShowOverTaskbar();
            else if (!active && layer.Visible)
                layer.Hide();
        }
    }

    private void DisableImmersive()
    {
        ResizeWorkspace(normalArea);
        StopImmersive();
        miniMap.Controls["leaveFullscreen"]?.Hide();
    }

    private void StopImmersive()
    {
        immersiveLayer?.Dispose();
        immersiveLayer = null;
        if (fullscreenMarked)
        {
            markFullscreen(Handle, false);
            fullscreenMarked = false;
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || manualEdit is not null || HasMaximizedWindow())
            return;
        pan = (e.Location, pendingView ?? view);
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (pan is not { } drag)
            return;
        QueueView(drag.Initial.Pan(e.X - drag.Origin.X, e.Y - drag.Origin.Y));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || pan is not { } drag)
            return;
        pan = null;
        Capture = false;
        QueueView(drag.Initial.Pan(e.X - drag.Origin.X, e.Y - drag.Origin.Y));
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture)
            pan = null;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Point screen = PointToScreen(e.Location);
        if (miniMap.Visible && Native.OwnsPoint(miniMap.Handle, screen))
            ZoomFromMap(e.Delta);
        else if (ClientRectangle.Contains(e.Location) && Native.OwnsPoint(Handle, screen))
            ZoomAt(e.Location, e.Delta);
    }

    private void ZoomFromMap(int delta) => ZoomAt(new Point(ClientSize.Width / 2, ClientSize.Height / 2), delta);

    internal bool HandleMaximizedCaptionButton(bool down, Point point)
    {
        var press = restoreCaptionPress;
        restoreCaptionPress = null;
        if (!down)
        {
            if (press is not { } captured)
                return false;
            if (Native.IsZoomed(captured.Target.Handle) &&
                Native.CaptionButtonAt(captured.Target, point) == captured.Button)
                Native.RestoreMaximizedWindow(captured.Target);
            return true;
        }

        if (closing || pan is not null)
            return false;
        nint hit = Native.RootWindowAt(point);
        if (!chordTargets.Contains(hit) || !Native.IsZoomed(hit) || Native.IsIconic(hit))
            return false;
        Native.Candidate? target = windows.Find(window => window.Target.Handle == hit)?.Target;
        if (target is null)
            return false;
        Native.Region button = Native.CaptionButtonAt(target, point);
        if (button is not (Native.Region.Minimize or Native.Region.Close))
            return false;
        restoreCaptionPress = (target, button);
        return true;
    }

    private nint PanChordTargetAt(Point point, MouseButtons firstButton)
    {
        if (closing || pan is not null || manualEdit is not null ||
            !workArea.Contains(point) || Native.MouseChordModifierDown() || HasMaximizedWindow())
            return 0;
        nint hit = Native.RootWindowAt(point);
        if (hit == Handle)
            return firstButton == MouseButtons.Right ? hit : 0;
        return (chordTargets.Contains(hit) &&
            windows.Any(window => window.Target.Handle == hit && Native.IsTarget(window.Target))) ? hit : 0;
    }

    private void StartChordPan(Point point) => chordPan = (point, pendingView ?? view);

    private void MoveChordPan(Point point)
    {
        if (chordPan is { } drag)
            QueueView(drag.Initial.Pan(point.X - drag.Origin.X, point.Y - drag.Origin.Y));
    }

    private void EndChordPan(Point point)
    {
        MoveChordPan(point);
        chordPan = null;
    }

    private void ZoomAt(Point anchor, int delta)
    {
        if (delta == 0 || pan is not null || chordPan is not null ||
            manualEdit is not null || HasMaximizedWindow())
            return;
        Viewport current = pendingView ?? view;
        if (current.Scale < MinimumScale)
        {
            if (delta > 0)
                QueueView(current.Zoom(anchor, MinimumScale / current.Scale, MinimumScale), ZoomUpdateInterval);
            return;
        }
        QueueView(current.Zoom(anchor, MathF.Pow(1.1547f, delta / 120f), MinimumScale), ZoomUpdateInterval);
    }

    private void QueueView(Viewport next, int interval = PanUpdateInterval)
    {
        if (next == (pendingView ?? view))
            return;
        pendingView = next;
        if (!viewTimer.Enabled)
        {
            viewTimer.Interval = interval;
            viewTimer.Start();
        }
        else if (interval < viewTimer.Interval)
            viewTimer.Interval = interval;
    }

    private void FlushView(bool paintPanImmediately = false)
    {
        viewTimer.Stop();
        if (pendingView is { } next)
        {
            pendingView = null;
            MoveCanvas(next, paintPanImmediately);
        }
    }

    private void Jump(PointF point)
    {
        FlushView();
        MoveCanvas(CanvasLayout.CenterOn(point, ClientSize, view.Scale));
    }

    private void FrameSelection(RectangleF selection)
    {
        FlushView();
        MoveCanvas(CanvasLayout.FitSelection(selection, ClientSize, Viewport.MinimumScale, Viewport.MaximumScale));
    }

    private void PanFromMap(PointF point) =>
        QueueView(CanvasLayout.CenterOn(point, ClientSize, pendingView?.Scale ?? view.Scale));

    private void GoHome()
    {
        FlushView();
        Viewport destination = home is { } saved
            ? CanvasLayout.CenterOn(new PointF(saved.X, saved.Y), ClientSize, saved.Scale)
            : StartingView;
        if (MoveCanvas(destination))
            BeginInvoke(RaiseWindows);
    }

    private void ConfirmExit()
    {
        using System.Windows.Forms.Timer afterPromptOpened = new() { Interval = 15 };
        afterPromptOpened.Tick += (_, _) =>
        {
            nint owner = miniMap.Handle;
            nint prompt = Native.GetWindow(owner, 6); // GW_ENABLEDPOPUP
            if (prompt == 0 || prompt == owner || !Native.IsWindowVisible(prompt))
                return;
            afterPromptOpened.Stop();
            RaiseWindows();
        };
        afterPromptOpened.Start();
        if (MessageBox.Show(miniMap, "DCAを終了しますか？", "Desktop Canvas",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
            Close();
        else
            BeginInvoke(RaiseWindows);
    }

    private void HandleHomeMenuStage(MiniMap.HomeMenuStage stage)
    {
        if (closing)
            return;
        RecordHomeFront(stage.ToString());
        switch (options.HomeFront, stage)
        {
            case ("down", MiniMap.HomeMenuStage.ButtonDown):
            case ("before", MiniMap.HomeMenuStage.BeforeOpen):
            case ("after", MiniMap.HomeMenuStage.AfterOpen):
                RunHomeFront("ReturnToCanvas", ReturnToCanvas);
                break;
            case ("after-z", MiniMap.HomeMenuStage.AfterOpen):
                RunHomeFront("RaiseWindows", RaiseWindows);
                break;
        }
    }

    private void RunHomeFront(string operation, Action action)
    {
        RecordHomeFront($"{operation} 開始");
        action();
        RecordHomeFront($"{operation} 終了");
    }

    internal string DescribeHomeFront() => $"DCA {Program.BuildVersion} ／ 方式 {options.HomeFront}\r\n" +
        (homeFrontLog.Count == 0 ? "記録はまだありません。" : string.Join("\r\n", homeFrontLog));

    private void RecordHomeFront(string label)
    {
        nint foreground = Native.GetForegroundWindow();
        string foregroundLabel = foreground == 0 ? "なし" : "その他";
        if (foreground == Handle)
            foregroundLabel = "DCA";
        else if (foreground == miniMap.Handle)
            foregroundLabel = "ミニマップ";
        else if (miniMap.HomeMenu is { IsHandleCreated: true } popup && foreground == popup.Handle)
            foregroundLabel = "ホームメニュー";

        Dictionary<nint, int> ranks = [];
        int rank = 0;
        for (nint handle = Native.GetWindow(Handle, 0); handle != 0; handle = Native.GetWindow(handle, 2))
            if (IsVisible(handle))
                ranks[handle] = ++rank;

        List<string> states = [];
        for (int i = 0; i < windows.Count; i++)
        {
            nint handle = windows[i].Target.Handle;
            if (!ranks.TryGetValue(handle, out int position) || !Native.GetWindowRect(handle, out Native.Rect bounds))
                continue;
            if (handle == foreground)
                foregroundLabel = $"AoD#{i + 1}";
            Rectangle visible = Rectangle.Intersect(workArea, bounds.Bounds);
            string center = "範囲外";
            if (!visible.IsEmpty)
                center = Native.OwnsPoint(handle, new Point(visible.X + visible.Width / 2, visible.Y + visible.Height / 2))
                    ? "AoD" : "他窓";
            states.Add($"AoD#{i + 1}={position}位・中央{center}");
        }
        if (homeFrontLog.Count == 60)
            homeFrontLog.Dequeue();
        string menuState = miniMap.HomeMenu?.Visible == true ? "表示" : "非表示";
        homeFrontLog.Enqueue($"{++homeFrontSequence:000} {label} ｜ メニュー={menuState} ｜ 前面={foregroundLabel} ｜ " +
            string.Join("、", states));
    }

    private void SaveHome()
    {
        FlushView();
        if (closing || manualEdit is not null || HasMaximizedWindow())
            return;
        PointF center = view.Unproject(new PointF(ClientSize.Width / 2f, ClientSize.Height / 2f));
        HomePosition next = new(center.X, center.Y, view.Scale);
        if (next.Save(homePath))
        {
            home = next;
            tray.ShowBalloonTip(2200, "DCA", "現在の位置と倍率をホームに設定しました。", ToolTipIcon.Info);
        }
        else
            tray.ShowBalloonTip(4000, "DCA", "ホーム位置を保存できませんでした。", ToolTipIcon.Warning);
    }

    private static Icon? ReadIcon(uint processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)processId);
            return process.MainModule?.FileName is { } path ? Icon.ExtractAssociatedIcon(path) : null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
            or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    internal bool MoveCanvas(Viewport next, bool paintPanImmediately = false)
    {
        if (closing || manualEdit is not null || HasMaximizedWindow())
            return false;
        next = CanvasLayout.KeepVisibleIn(next, ClientSize, worldBounds);
        if (view == next)
            return true;
        Window[] live = windows.Where(window => Native.IsTarget(window.Target)).ToArray();
        Window[] visible = live.Where(window => IsVisible(window.Target.Handle)).ToArray();
        bool resize = view.Scale != next.Scale;
        if (visible.Length > 0 && !MoveWindows(visible, next, resize))
        {
            SyncLayout();
            return false;
        }
        foreach (Window window in live)
            window.NeedsPlacement = !IsVisible(window.Target.Handle);
        view = next;
        bool paintNow = paintPanImmediately && !resize && wallpaper is not null;
        if (paintNow)
        {
            Invalidate();
            Update();
        }
        chromeZoom?.Publish(view.Scale);
        SyncLayout(observeSizes: resize);
        if (!paintNow)
            Invalidate();
        immersiveLayer?.Invalidate();
        return true;
    }

    private bool MoveWindows(Window[] visible, Viewport next, bool resize)
    {
        if (options.KeepWindowSize)
            return SubmitWindowBatch(visible, next, resize: false);
        if (options.RespectWindowLimits)
            return SubmitWindowBatch(visible, next, resize);

        List<Window> batch = [];
        List<(Window Window, Rectangle Bounds, bool Resize)> individual = [];
        foreach (Window window in visible)
        {
            bool resizeWindow = resize || window.NeedsPlacement;
            Rectangle requested = RequestedBounds(window, next);
            bool moveOversized = !resizeWindow && window.IsOversized && Native.CanResize(window.Target.Handle);
            if (moveOversized || (resizeWindow && CanResizeDirectly(window, requested.Size)))
                individual.Add((window, requested, resizeWindow));
            else
                batch.Add(window);
        }
        if (batch.Count != 0 && !SubmitWindowBatch(batch, next, resize))
            return false;

        bool moved = batch.Count != 0;
        foreach (var (window, requested, resizeWindow) in individual)
        {
            nint handle = window.Target.Handle;
            const uint flags = Native.PreserveZOrder | Native.PreserveOwnerOrder | Native.NoActivate |
                Native.SkipChangingNotification;
            if (!resizeWindow)
            {
                if (Native.SetWindowPos(handle, 0, requested.X, requested.Y, 0, 0, flags | Native.PreserveSize) ||
                    SubmitWindowBatch([window], next, resize: false))
                    moved = true;
                continue;
            }

            uint dpi = window.MeasurementDpi;
            if (Native.SetWindowPos(handle, 0, requested.X, requested.Y, requested.Width, requested.Height, flags) &&
                Native.GetDpiForWindow(handle) == dpi && Native.GetWindowRect(handle, out Native.Rect actual) &&
                SameBounds(requested, actual.Bounds))
            {
                window.IsOversized = true;
                moved = true;
            }
            else if (SubmitWindowBatch([window], next, resize: true))
            {
                batch.Add(window);
                moved = true;
            }
        }

        foreach (Window window in batch)
        {
            if (!resize && !window.NeedsPlacement)
                continue;
            window.IsOversized = false;
            nint handle = window.Target.Handle;
            if (!Native.CanResize(handle) || !Native.GetWindowRect(handle, out Native.Rect measured))
                continue;
            Size requested = RequestedBounds(window, next).Size;
            Size actual = measured.Bounds.Size;
            ObserveLimits(window, requested, actual);
            if (requested.Width - actual.Width > 1 || requested.Height - actual.Height > 1)
            {
                Size size = new(Math.Max(requested.Width, actual.Width), Math.Max(requested.Height, actual.Height));
                window.IsOversized = Native.SetWindowPos(handle, 0, 0, 0, size.Width, size.Height,
                    Native.PreserveLocation | Native.PreserveZOrder | Native.PreserveOwnerOrder | Native.NoActivate |
                    Native.SkipChangingNotification);
            }
        }
        return moved;
    }

    private static bool CanResizeDirectly(Window window, Size requested)
    {
        Size smallest = window.SmallestNormal;
        Size maximum = window.ObservedMaximum;
        // An observed normal size is a safe floor for bypassing the default size checks.
        if (smallest.IsEmpty || requested.Width < smallest.Width || requested.Height < smallest.Height ||
            !((maximum.Width > 0 && requested.Width - maximum.Width > 1) ||
              (maximum.Height > 0 && requested.Height - maximum.Height > 1)))
            return false;
        nint handle = window.Target.Handle;
        return window.MeasurementDpi != 0 && Native.GetDpiForWindow(handle) == window.MeasurementDpi &&
            Native.CanResize(handle);
    }

    private static void ObserveNormalSize(Window window, Size actual, uint dpi)
    {
        if (dpi == 0 || actual.Width <= 0 || actual.Height <= 0)
            return;
        Size previous = window.SmallestNormal;
        window.SmallestNormal = previous.IsEmpty ? actual :
            new Size(Math.Min(previous.Width, actual.Width), Math.Min(previous.Height, actual.Height));
    }

    private static void ObserveLimits(Window window, Size requested, Size actual)
    {
        uint dpi = Native.GetDpiForWindow(window.Target.Handle);
        ResetMeasurementsOnDpiChange(window, dpi);
        Size previous = window.ObservedMaximum;
        window.ObservedMaximum = new Size(ObserveMaximum(previous.Width, requested.Width, actual.Width),
            ObserveMaximum(previous.Height, requested.Height, actual.Height));
        ObserveNormalSize(window, actual, dpi);
    }

    private static void ResetMeasurementsOnDpiChange(Window window, uint dpi)
    {
        if (window.MeasurementDpi == dpi)
            return;
        window.MeasurementDpi = dpi;
        window.SmallestNormal = Size.Empty;
        window.ObservedMaximum = Size.Empty;
    }

    private static int ObserveMaximum(int knownMaximum, int requested, int actual)
    {
        if (requested - actual > 1)
            return actual;
        return actual > knownMaximum + 1 ? 0 : knownMaximum;
    }

    private bool SubmitWindowBatch(IReadOnlyList<Window> windowsToMove, Viewport next, bool resize)
    {
        nint batch = Native.BeginDeferWindowPos(windowsToMove.Count);
        foreach (Window window in windowsToMove)
        {
            if (batch == 0)
                return false;
            Rectangle bounds = RequestedBounds(window, next);
            nint handle = window.Target.Handle;
            uint flags = Native.PreserveZOrder | Native.NoActivate;
            if (options.KeepWindowSize || (!resize && !window.NeedsPlacement) || !Native.CanResize(handle))
                flags |= Native.PreserveSize;
            batch = Native.DeferWindowPos(batch, window.Target.Handle, 0,
                bounds.X, bounds.Y, bounds.Width, bounds.Height, flags);
        }
        return batch != 0 && Native.EndDeferWindowPos(batch);
    }

    private Rectangle RequestedBounds(Window window, Viewport viewport)
    {
        Rectangle bounds = Rectangle.Round(viewport.Project(window.World));
        bounds.Offset(workArea.Location);
        if (options.KeepWindowSize)
            return new Rectangle(bounds.Location, Size.Round(window.World.Size));
        return new Rectangle(bounds.Location, new Size(Math.Max(1, bounds.Width), Math.Max(1, bounds.Height)));
    }

    private RectangleF ToWorld(Rectangle screen)
    {
        PointF location = view.Unproject(new Point(screen.X - workArea.X, screen.Y - workArea.Y));
        return new RectangleF(location, new SizeF(screen.Width / view.Scale, screen.Height / view.Scale));
    }

    private static bool IsVisible(nint window) => Native.IsWindowVisible(window) && !Native.IsIconic(window);

    private bool HasMaximizedWindow() => windows.Any(window => Native.IsTarget(window.Target) &&
        IsVisible(window.Target.Handle) && Native.IsZoomed(window.Target.Handle));

    private void SyncLayout(bool observeSizes = true)
    {
        PruneClosedWindows();
        if (manualEdit is { } edit && (!windows.Contains(edit.Window) || !IsVisible(edit.Window.Target.Handle)))
            manualEdit = null;
        Window[] returning = windows.Where(window => window.NeedsPlacement && IsVisible(window.Target.Handle) &&
            !Native.IsZoomed(window.Target.Handle)).ToArray();
        if (returning.Length != 0 && MoveWindows(returning, view, resize: true))
            foreach (Window window in returning)
                window.NeedsPlacement = false;
        foreach (Window window in windows)
        {
            nint handle = window.Target.Handle;
            window.Actual = IsVisible(handle) && Native.GetWindowRect(handle, out Native.Rect bounds)
                ? bounds.Bounds : null;
            if (window.Actual is { } actual && !Native.IsZoomed(handle))
            {
                window.LastNormal = actual;
                if (observeSizes && !options.KeepWindowSize && !options.RespectWindowLimits)
                {
                    uint dpi = Native.GetDpiForWindow(handle);
                    ResetMeasurementsOnDpiChange(window, dpi);
                    if (!window.IsOversized)
                        ObserveNormalSize(window, actual.Size, dpi);
                }
            }
        }
        RefreshMap();
    }

    private void PruneClosedWindows()
    {
        windows.RemoveAll(window =>
        {
            if (Native.IsTarget(window.Target))
                return false;
            chordTargets.Remove(window.Target.Handle);
            return true;
        });
        if (chromeZoom is not null && !windows.Any(window => window.Target.ProcessName == "chrome"))
            StopChromeZoom();
    }

    private void RefreshMap()
    {
        worldBounds = CanvasLayout.WorldBounds(ClientSize, windows.Select(window =>
        {
            RectangleF footprint = window.World;
            if (options.KeepWindowSize)
                footprint.Size = new SizeF(window.LastNormal.Width / Viewport.MinimumScale,
                    window.LastNormal.Height / Viewport.MinimumScale);
            return Rectangle.Round(footprint);
        }));
        MiniMap.WindowShape[] shapes = windows.Where(window => IsVisible(window.Target.Handle))
            .Select(window =>
            {
                Icon? icon = icons.GetValueOrDefault(window.Target.ProcessId);
                if (options.KeepWindowSize)
                    return new MiniMap.WindowShape(ToWorld(window.Actual ?? RequestedBounds(window, view)), Icon: icon);
                if (window.Actual is not { } actual || SameBounds(RequestedBounds(window, view), actual))
                    return new MiniMap.WindowShape(window.World, Icon: icon);
                return new MiniMap.WindowShape(ToWorld(actual), window.World, icon);
            }).ToArray();
        Rectangle mapBounds = worldBounds;
        foreach (MiniMap.WindowShape shape in shapes)
            if (options.KeepWindowSize || shape.Reference.HasValue)
                mapBounds = Rectangle.Union(mapBounds, Rectangle.FromLTRB((int)MathF.Floor(shape.Bounds.Left),
                    (int)MathF.Floor(shape.Bounds.Top), (int)MathF.Ceiling(shape.Bounds.Right),
                    (int)MathF.Ceiling(shape.Bounds.Bottom)));
        miniMap.PresentLayout(mapBounds, shapes, view, ClientSize);
    }

    private static bool SameBounds(Rectangle requested, Rectangle actual) =>
        Math.Abs(requested.Left - actual.Left) <= 1 && Math.Abs(requested.Top - actual.Top) <= 1 &&
        Math.Abs(requested.Right - actual.Right) <= 1 && Math.Abs(requested.Bottom - actual.Bottom) <= 1;

    internal string DescribeDimensions()
    {
        SyncLayout();
        string mode = options.KeepWindowSize ? "実窓サイズ固定"
            : $"上限を超える拡大 {(options.RespectWindowLimits ? "オフ" : "オン")}";
        List<string> lines = [$"DCA {Program.BuildVersion} ／ 表示倍率 {view.Scale * 100:0.##}% ／ {mode}"];
        if (windows.Count == 0)
            lines.Add("キャンバス上にAoDがありません。");
        foreach (Window window in windows)
        {
            Rectangle requested = RequestedBounds(window, view);
            string measured = window.Actual is { } actual ? $"{actual.Width} × {actual.Height} px" : "取得不可";
            lines.Add($"{window.Target.Title} ({window.Target.ProcessName}) ／ " +
                $"基準 {window.World.Width:0.##} × {window.World.Height:0.##} CRL ／ " +
                $"要求 {requested.Width} × {requested.Height} px ／ 実測 {measured}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private void ShowDimensions() => ShowTextReport("AoDの寸法", DescribeDimensions());

    private void ShowTextReport(string title, string content)
    {
        using Form dialog = new()
        {
            Text = title, StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(660, 320), MinimumSize = new Size(420, 220), KeyPreview = true,
        };
        TextBox details = new()
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            Text = content,
        };
        Button copy = new() { Text = "コピー", AutoSize = true };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(details.Text);
                copy.Text = "コピーしました";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                details.Focus();
                details.SelectAll();
                copy.Text = "Ctrl+Cでコピー";
            }
        };
        Button close = new() { Text = "閉じる", DialogResult = DialogResult.Cancel, AutoSize = true };
        FlowLayoutPanel buttons = new() { Dock = DockStyle.Bottom, AutoSize = true };
        buttons.Controls.AddRange([copy, close]);
        dialog.Controls.Add(details);
        dialog.Controls.Add(buttons);
        dialog.CancelButton = close;
        dialog.ShowDialog();
    }

    private void OnWindowEvent(nint hook, uint kind, nint handle, int objectId, int childId, uint thread, uint time)
    {
        if (closing || objectId != 0 || childId != 0)
            return;
        if (kind == Native.MoveSizeStart)
        {
            Window? window = windows.Find(candidate => candidate.Target.Handle == handle);
            if (window is not null && Native.IsTarget(window.Target) && !Native.IsZoomed(handle))
            {
                pendingView = null;
                manualEdit = (window, window.LastNormal);
            }
            return;
        }
        if (manualEdit is not { } edit || edit.Window.Target.Handle != handle)
            return;
        manualEdit = null;
        if (!Native.IsTarget(edit.Window.Target) || !IsVisible(handle) || Native.IsZoomed(handle) ||
            !Native.GetWindowRect(handle, out Native.Rect bounds))
            return;

        Rectangle actual = bounds.Bounds;
        RectangleF world = edit.Window.World;
        RectangleF changed = ToWorld(actual);
        if (options.KeepWindowSize)
            changed.Size = actual.Size;
        Rectangle previousProjection = RequestedBounds(edit.Window, view);
        // A move keeps the intended size even if the real window was clamped.
        edit.Window.World = new RectangleF(
            EditedCoordinate(world.X, changed.X, actual.X, edit.Before.X, previousProjection.X),
            EditedCoordinate(world.Y, changed.Y, actual.Y, edit.Before.Y, previousProjection.Y),
            actual.Width == edit.Before.Width ? world.Width : changed.Width,
            actual.Height == edit.Before.Height ? world.Height : changed.Height);
        if (edit.Before.Size != actual.Size)
        {
            edit.Window.ObservedMaximum = Size.Empty;
            edit.Window.SmallestNormal = Size.Empty;
            edit.Window.IsOversized = false;
        }
        SyncLayout();
    }

    private float EditedCoordinate(float world, float changed, int actual, int before, int projected)
    {
        if (actual == before)
            return world;
        return before == projected ? world + (actual - before) / view.Scale : changed;
    }

    internal void ReturnToCanvas()
    {
        Activate();
        RefreshWorkspaceForeground(Native.GetForegroundWindow(), restoreWindows: false);
        RaiseWindows();
    }

    private void RaiseWindows()
    {
        if (closing)
            return;
        statusTrace?.Invoke("aod restack");
        Dictionary<nint, bool> selected = windows
            .Where(window => Native.IsTarget(window.Target) && IsVisible(window.Target.Handle))
            .ToDictionary(window => window.Target.Handle, window => window.IsOversized);
        List<nint> ordered = [];
        for (nint window = Native.GetWindow(Handle, 0); window != 0; window = Native.GetWindow(window, 2))
            if (selected.ContainsKey(window))
                ordered.Add(window);
        const uint flags = Native.PreserveLocation | Native.PreserveSize | Native.NoActivate | Native.PreserveOwnerOrder;
        for (int index = ordered.Count - 1; index >= 0; index--)
        {
            nint handle = ordered[index];
            // Some windows reapply their normal size limit even on a Z-order-only update.
            uint windowFlags = selected[handle] ? flags | Native.SkipChangingNotification : flags;
            Native.SetWindowPos(handle, 0, 0, 0, 0, 0, windowFlags);
        }
        // Activating the background can leave it first in Z order even when
        // the other windows were raised without activating them.
        if (ordered.Count != 0)
            Native.SetWindowPos(Handle, ordered[^1], 0, 0, 0, 0, flags);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel)
            return;
        closing = true;
        StopWatchingForeground();
        StopImmersive();
        StopPanChord();
        StopChromeZoom();
        StopWatchingWindowMoves();
        layoutTimer.Stop();
        viewTimer.Stop();
        miniMap.Hide();
        statusBar.Hide();
        tray.Visible = false;
        List<string> failed = [];
        foreach (Window window in windows)
        {
            if (!Native.IsTarget(window.Target))
                continue;
            nint handle = window.Target.Handle;
            if ((!Native.TryPlacement(handle, out Native.Placement current) ||
                current.ShowCommand != window.Original.ShowCommand ||
                current.Normal.Bounds != window.Original.Normal.Bounds) &&
                !Native.SetWindowPlacement(handle, window.Original))
                failed.Add(window.Target.Title);
        }
        if (failed.Count != 0 && e.CloseReason == CloseReason.UserClosing)
            MessageBox.Show(this, $"次の窓の位置を復元できませんでした。\n{string.Join("\n", failed)}", Text);
    }

    private void StopWatchingWindowMoves()
    {
        if (moveSizeHook != 0)
        {
            Native.UnhookWinEvent(moveSizeHook);
            moveSizeHook = 0;
        }
    }

    private void StopWatchingForeground()
    {
        if (foregroundHook == 0)
            return;
        Native.UnhookWinEvent(foregroundHook);
        foregroundHook = 0;
    }

    private void StartChromeZoom()
    {
        if (options.KeepWindowSize || chromeZoom is not null)
            return;
        try
        {
            chromeZoom = new ChromeZoomFeed(view.Scale);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            tray.ShowBalloonTip(5000, "DCA", "Chromeへの倍率連動を開始できませんでした。別のDCAが開いていないか確認してください。",
                ToolTipIcon.Warning);
        }
    }

    private void StopChromeZoom()
    {
        chromeZoom?.Dispose();
        chromeZoom = null;
    }

    private void StopPanChord()
    {
        panChord?.Dispose();
        panChord = null;
        chordPan = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopWatchingForeground();
            StopImmersive();
            StopPanChord();
            StopChromeZoom();
            StopWatchingWindowMoves();
            layoutTimer.Dispose();
            viewTimer.Dispose();
            miniMap.Dispose();
            statusBar.Dispose();
            foreach (Icon? icon in icons.Values)
                icon?.Dispose();
            tray.Dispose();
            menu.Dispose();
            wallpaper?.Dispose();
        }
        base.Dispose(disposing);
    }
}
