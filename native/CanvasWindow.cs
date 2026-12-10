using System.Diagnostics;

namespace DesktopCanvas;

internal sealed class CanvasWindow : Form
{
    private sealed class Tile(Native.Candidate target, Rectangle world, nint thumbnail)
    {
        internal Native.Candidate Target { get; } = target;
        internal Rectangle World { get; set; } = world;
        internal nint Thumbnail { get; set; } = thumbnail;
        internal Size SourceSize { get; set; }
        internal (Rectangle Destination, Rectangle Source)? LastFrame { get; set; }
        internal bool DirectInput { get; set; }
        internal (Size Original, long StartedAt)? PendingResize { get; set; }
    }

    private readonly Rectangle workArea;
    private readonly Func<nint, Rectangle, Rectangle, bool> updateThumbnail;
    private readonly List<Tile> tiles = [];
    private readonly System.Windows.Forms.Timer health = new() { Interval = 300 };
    private readonly System.Windows.Forms.Timer nextFrame = new() { Interval = 16 };
    private readonly NotifyIcon tray;
    private readonly ContextMenuStrip trayMenu = new();
    private readonly CanvasBackdrop? wallpaper;
    private readonly MiniMap miniMap;
    private readonly CanvasRecovery recovery;
    private readonly Dictionary<Native.Candidate, Native.Placement> originals = [];
    private readonly Queue<(long Input, long Begin, long Windows, long Wallpaper)> timings = new();
    private Rectangle worldBounds;
    private Viewport view = Viewport.Home;
    private Viewport displayedView = Viewport.Home;
    private (Point Origin, Viewport Initial)? panPress;
    private bool panning;
    private int frameCount;
    private double totalFrameMs, slowestFrameMs;
    private (Tile Tile, Point Point, Native.Region Region, Rectangle Original, float Scale)? leftPress;
    private (Tile Tile, Viewport Previous, Dictionary<Tile, Rectangle> Layout)? canvasFocus;
    private bool started, stopping, routingPointer;
    private long inputAt;
    private CompositionProbe? probe;
    private string? startupNotice;
    internal Viewport DisplayedView => displayedView;
    internal bool IsCanvasMaximized => canvasFocus is not null;

    internal CanvasWindow(Rectangle workArea, Func<nint, Rectangle, Rectangle, bool>? updateThumbnail = null)
    {
        this.workArea = workArea;
        this.updateThumbnail = updateThumbnail ?? Native.UpdateThumbnail;
        Text = $"DCA {Program.BuildVersion} — キャンバス";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = workArea;
        TopMost = true;
        ShowInTaskbar = true;
        KeyPreview = true;
        DoubleBuffered = true;
        SetStyle(ControlStyles.Opaque, true);
        BackColor = SystemColors.Desktop;
        wallpaper = CanvasBackdrop.Load(workArea.Size);
        worldBounds = CanvasLayout.WorldBounds(workArea.Size, []);
        miniMap = new(workArea, Jump);
        recovery = new(workArea, RestoreCanvasFocus);
        trayMenu.Items.Add("DCA を前面に表示", null, (_, _) => ReturnToCanvas());
        trayMenu.Items.Add("表示位置を戻す", null, (_, _) =>
        {
            RestoreCanvasFocus();
            view = Viewport.Home;
            ReturnToCanvas();
        });
        ToolStripMenuItem magnification = new("検証用の表示倍率");
        foreach (float scale in new[] { .25f, .5f, .75f, 1f, 2f })
            magnification.DropDownItems.Add($"{scale * 100:0}%", null, (_, _) =>
            {
                RestoreCanvasFocus();
                SetView(CanvasLayout.CenterOn(view.Unproject(new PointF(ClientSize.Width / 2f,
                    ClientSize.Height / 2f)), ClientSize, scale));
                ReturnToCanvas();
            });
        trayMenu.Items.Add(magnification);
        trayMenu.Items.Add("描画処理時間", null, (_, _) => ShowFrameTimings());
        trayMenu.Items.Add("描画時刻をCSVに保存", null, (_, _) => SaveTimings());
        trayMenu.Items.Add("壁紙と窓のずれを計測", null, async (_, _) => await MeasureComposition());
        trayMenu.Items.Add("終了して窓位置を復元", null, (_, _) => Close());
        tray = new() { Icon = SystemIcons.Application, Text = "Desktop Canvas", ContextMenuStrip = trayMenu };
        tray.DoubleClick += (_, _) => ReturnToCanvas();
        health.Tick += (_, _) => CheckTargets();
        nextFrame.Tick += (_, _) =>
        {
            nextFrame.Stop();
            if (Visible && !stopping && !routingPointer)
                Render();
        };
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        miniMap.Show(this);
        if (startupNotice is not null)
            ShowNotice(startupNotice);
    }

    internal string? Start(IReadOnlyList<Native.Candidate> targets, bool directInput)
    {
        if (targets.Count == 0)
            return "机に置く窓を1つ以上選んでください。";
        List<string> unsupported = [];
        foreach (Native.Candidate target in targets)
        {
            nint handle = target.Handle;
            if (!Native.IsTarget(target) || !Native.IsWindowVisible(handle) || Native.IsIconic(handle) ||
                !Native.TryFrame(handle, out Rectangle frame))
            {
                unsupported.Add($"窓の状態確認：{target.Title}");
                continue;
            }
            if (Native.DwmRegisterThumbnail(Handle, handle, out nint thumbnail) != 0)
            {
                unsupported.Add($"描画の登録：{target.Title}");
                continue;
            }
            frame.Offset(-workArea.X, -workArea.Y);
            Tile tile = new(target, frame, thumbnail) { DirectInput = directInput && target.ExperimentalInput };
            if (!RefreshSourceSize(tile))
            {
                unsupported.Add($"描画元のサイズ取得：{target.Title}");
                Native.DwmUnregisterThumbnail(thumbnail);
                continue;
            }
            tiles.Add(tile);
        }
        if (unsupported.Count > 0)
            startupNotice = $"「{unsupported[0]}」に失敗しました。表示できなかった窓：{unsupported.Count} 件。";
        RefreshWorldBounds();
        Render();
        started = true;
        tray.Visible = true;
        health.Start();
        return null;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (wallpaper is null)
            e.Graphics.Clear(BackColor);
        else
            wallpaper.Draw(e.Graphics, displayedView, e.ClipRectangle);
        probe?.Paint(e.Graphics, displayedView);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (probe is not null || routingPointer || e.Button != MouseButtons.Left)
            return;
        MarkInput();
        if (Hit(e.Location) is { } tile)
        {
            Native.Region region = InputRegion(tile, e.Location);
            leftPress = (tile, e.Location, region, tile.World, displayedView.Scale);
            Capture = true;
            return;
        }
        if (canvasFocus is not null)
            return;
        panPress = (e.Location, view);
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (probe is not null || panPress is not null || leftPress is not null)
            MarkInput();
        UpdatePan(e.Location);
        UpdateTileDrag(e.Location);
    }

    private void UpdatePan(Point position)
    {
        if (panPress is not { } press || (!panning && WithinClick(press.Origin, position)))
            return;
        panning = true;
        Cursor = Cursors.SizeAll;
        SetView(press.Initial.Pan(position.X - press.Origin.X, position.Y - press.Origin.Y));
    }

    protected override async void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (probe is not null || routingPointer)
            return;
        if (e.Button == MouseButtons.Right && Hit(e.Location) is { } rightTile)
        {
            Native.Region region = InputRegion(rightTile, e.Location);
            if (region == Native.Region.Client)
                await RouteInput(rightTile, e.Location, e.Location, MouseButtons.Right);
            else if (region == Native.Region.Unavailable)
                ShowNotice("入力 / AoD 内のクリック位置を判定できませんでした。");
            return;
        }
        if (e.Button != MouseButtons.Left)
            return;
        if (panPress is not null)
        {
            UpdatePan(e.Location);
            EndPan();
            return;
        }
        if (leftPress is not { } click)
            return;
        bool dragged = !WithinClick(click.Point, e.Location) || panning;
        if (dragged)
            UpdateTileDrag(e.Location);
        leftPress = null;
        panning = false;
        Cursor = Cursors.Default;
        if (dragged)
        {
            if (click.Region == Native.Region.Client && Hit(e.Location) == click.Tile)
            {
                await RouteInput(click.Tile, click.Point, e.Location, MouseButtons.Left);
                return;
            }
            if (click.Region == Native.Region.ResizeCorner && click.Tile.World.Size != click.Original.Size)
                CommitResize(click.Tile, click.Original);
            RefreshWorldBounds();
            QueueFrame();
            return;
        }
        if (Hit(e.Location) != click.Tile)
            return;

        Tile tile = click.Tile;
        if (click.Region == Native.Region.Maximize || (ModifierKeys & Keys.Shift) != 0)
        {
            ToggleCanvasFocus(tile);
            return;
        }
        if (click.Region == Native.Region.Unavailable)
            ShowNotice("入力 / AoD 内のクリック位置を判定できませんでした。");
        if (click.Region != Native.Region.Client)
            return;
        await RouteInput(tile, e.Location, e.Location, MouseButtons.Left);
    }

    protected override async void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (probe is not null || routingPointer || panPress is not null || leftPress is not null)
            return;

        if (Hit(e.Location) is { } tile)
        {
            if (e.Delta != 0)
                await RouteInput(tile, e.Location, e.Location, MouseButtons.None, e.Delta);
            return;
        }

        if (canvasFocus is null)
        {
            MarkInput();
            SetView(view.Zoom(e.Location, MathF.Pow(1.1547f, e.Delta / 120f)));
        }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture)
        {
            if (leftPress is { } press && panning)
            {
                press.Tile.World = press.Original;
                QueueFrame();
            }
            panPress = null;
            panning = false;
            leftPress = null;
            Cursor = Cursors.Default;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape && canvasFocus is not null)
        {
            RestoreCanvasFocus();
            e.Handled = true;
        }
        if (e.KeyCode == Keys.Home)
        {
            RestoreCanvasFocus();
            SetView(Viewport.Home);
        }
    }

    private static bool WithinClick(Point origin, Point position) =>
        new Rectangle(origin.X - SystemInformation.DragSize.Width / 2,
            origin.Y - SystemInformation.DragSize.Height / 2,
            SystemInformation.DragSize.Width, SystemInformation.DragSize.Height).Contains(position);

    private Tile? Hit(Point point) => tiles.FindLast(tile =>
        (canvasFocus is null || canvasFocus.Value.Tile == tile) && displayedView.Project(tile.World).Contains(point));

    private Native.Region InputRegion(Tile tile, Point position)
    {
        if (!Native.TryFrame(tile.Target.Handle, out Rectangle source))
            return Native.Region.Unavailable;
        Rectangle shown = displayedView.Project(tile.World);
        Native.Region region = Native.HitRegion(tile.Target, Viewport.MapPoint(position, shown, source));
        if (canvasFocus is not null || region == Native.Region.Maximize)
            return region;
        if (tile.PendingResize is null && Native.CanResize(tile.Target.Handle) &&
            position.X >= shown.Right - 12 && position.Y >= shown.Bottom - 12)
            return Native.Region.ResizeCorner;
        if (region == Native.Region.Client && position.Y < shown.Top + Math.Min(9, shown.Height / 6))
            return Native.Region.Title;
        return region;
    }

    private void UpdateTileDrag(Point position)
    {
        if (canvasFocus is not null || leftPress is not { } press ||
            (!panning && WithinClick(press.Point, position)))
            return;
        int dx = (int)MathF.Round((position.X - press.Point.X) / press.Scale);
        int dy = (int)MathF.Round((position.Y - press.Point.Y) / press.Scale);
        if (press.Region == Native.Region.Title)
        {
            Rectangle moved = press.Original;
            moved.Offset(dx, dy);
            press.Tile.World = moved;
            Cursor = Cursors.SizeAll;
        }
        else if (press.Region == Native.Region.ResizeCorner && press.Tile.PendingResize is null)
        {
            press.Tile.World = new Rectangle(press.Original.Location, new Size(
                Math.Clamp(press.Original.Width + dx, 120, Math.Max(press.Original.Width, 2 * workArea.Width)),
                Math.Clamp(press.Original.Height + dy, 80, Math.Max(press.Original.Height, 2 * workArea.Height))));
            Cursor = Cursors.SizeNWSE;
        }
        else
            return;
        panning = true;
        QueueFrame();
    }

    private void CommitResize(Tile tile, Rectangle original)
    {
        nint handle = tile.Target.Handle;
        if (!Native.IsTarget(tile.Target) || !Native.CanResize(handle) ||
            !Native.TryPlacement(handle, out Native.Placement placement) ||
            !Native.GetWindowRect(handle, out Native.Rect outer))
        {
            tile.World = original;
            return;
        }
        if (!Native.SetWindowPos(handle, 0, 0, 0, outer.Bounds.Width + tile.World.Width - original.Width,
                outer.Bounds.Height + tile.World.Height - original.Height,
                Native.PreserveLocation | Native.PreserveZOrder | Native.NoActivate | Native.AsyncPosition))
        {
            tile.World = original;
            return;
        }
        originals.TryAdd(tile.Target, placement);
        tile.PendingResize = (original.Size, Stopwatch.GetTimestamp());
    }

    private void RefreshWorldBounds()
    {
        worldBounds = CanvasLayout.WorldBounds(ClientSize, tiles.Select(tile => tile.World));
        view = CanvasLayout.KeepVisibleIn(view, ClientSize, worldBounds);
    }

    private void Jump(PointF point)
    {
        if (probe is not null)
            return;
        RestoreCanvasFocus();
        MarkInput();
        SetView(CanvasLayout.CenterOn(point, ClientSize, view.Scale));
    }

    private void ToggleCanvasFocus(Tile tile)
    {
        MarkInput();
        if (canvasFocus is not null)
        {
            RestoreCanvasFocus();
            return;
        }
        canvasFocus = (tile, displayedView, tiles.ToDictionary(item => item, item => item.World));
        recovery.Present(this, IsCanvasMaximized);
        SetView(CanvasLayout.Fit(tile.World, ClientRectangle));
        QueueFrame();
    }

    private void RestoreCanvasFocus()
    {
        if (canvasFocus is not { } focus)
            return;
        canvasFocus = null;
        foreach (Tile tile in tiles)
            if (focus.Layout.TryGetValue(tile, out Rectangle placement))
                tile.World = placement;
        RefreshWorldBounds();
        view = CanvasLayout.KeepVisibleIn(focus.Previous, ClientSize, worldBounds);
        recovery.Present(this, focused: false);
        QueueFrame();
    }

    private async Task RouteInput(Tile tile, Point start, Point finish, MouseButtons button, int wheel = 0)
    {
        if (routingPointer || stopping)
            return;
        Rectangle display = DisplayedView.Project(tile.World);
        if (!display.Contains(start) || !display.Contains(finish))
            return;
        if (!Native.IsTarget(tile.Target) || !Native.TryFrame(tile.Target.Handle, out Rectangle source))
        {
            ShowNotice("入力 / 対象窓の確認に失敗しました。");
            return;
        }
        Point sourceStart = Viewport.MapPoint(start, display, source);
        Point sourceFinish = Viewport.MapPoint(finish, display, source);
        bool chromium = tile.Target.ProcessName is "chrome" or "msedge";
        if (!tile.DirectInput)
        {
            ShowNotice("入力 / この AoD のキャンバス内入力は無効か未対応です。");
            return;
        }

        string? failure;
        routingPointer = true;
        try
        {
            if (chromium)
                failure = await ScaledInput.Forward(this, tile.Target, sourceStart, sourceFinish, button, wheel);
            else if (wheel == 0 && (button != MouseButtons.Left || start != finish))
                failure = "このマウス操作は未対応です";
            else if (wheel == 0 && !Native.TryActivate(tile.Target))
                failure = "実窓のアクティブ化に失敗しました";
            else
                failure = Native.RouteMouse(tile.Target, sourceStart, wheel == 0 ? null : wheel)
                    ? null : "マウス入力の送信に失敗しました";
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            failure = $"入力処理を完了できませんでした（{error.GetType().Name}）";
        }
        finally
        {
            routingPointer = false;
            QueueFrame();
        }
        if (failure is not null && !stopping && !IsDisposed)
        {
            Native.SetWindowPos(Handle, new nint(-1), 0, 0, 0, 0,
                Native.PreserveLocation | Native.PreserveSize | Native.NoActivate);
            ShowNotice($"入力 / {failure}。");
        }
    }

    private void ShowNotice(string message)
    {
        if (Visible)
            recovery.Present(this, IsCanvasMaximized, message);
        else
            startupNotice = message;
    }

    private void EndPan()
    {
        panPress = null;
        panning = false;
        Capture = false;
        Cursor = Cursors.Default;
    }

    internal bool Render()
    {
        long startedAt = Stopwatch.GetTimestamp();
        bool backgroundChanged = displayedView != view;
        displayedView = view;

        List<(Tile Tile, string? Failure)>? recovered = null;
        foreach (Tile tile in tiles)
        {
            if (!UpdateTileFrame(tile))
                (recovered ??= []).Add((tile, RetryTileFrame(tile)));
        }
        if (recovered is not null)
        {
            foreach (var (tile, failure) in recovered)
            {
                if (failure is null)
                {
                    // The replacement thumbnail is registered above the previous thumbnails.
                    tiles.Remove(tile);
                    tiles.Add(tile);
                }
                else
                {
                    RemoveTile(tile);
                    ShowNotice($"描画 / {failure}：{tile.Target.Title}");
                }
            }
            RefreshWorldBounds();
            QueueFrame();
        }
        if (probe is not null && !probe.Submit(displayedView))
            return false;
        long windowsAt = Stopwatch.GetTimestamp();
        if (backgroundChanged)
        {
            Invalidate();
            Update();
        }
        long wallpaperAt = Stopwatch.GetTimestamp();
        if (probe is null && displayedView == view)
            miniMap.Present(worldBounds, tiles.Select(tile => tile.World), displayedView, ClientSize);
        if (timings.Count == 512)
            timings.Dequeue();
        timings.Enqueue((inputAt, startedAt, windowsAt, wallpaperAt));
        inputAt = 0;
        double elapsedMs = Stopwatch.GetElapsedTime(startedAt, wallpaperAt).TotalMilliseconds;
        frameCount++;
        totalFrameMs += elapsedMs;
        slowestFrameMs = Math.Max(slowestFrameMs, elapsedMs);
        return true;
    }

    private bool UpdateTileFrame(Tile tile)
    {
        Rectangle projected = displayedView.Project(tile.World);
        Rectangle visible = probe is null && (canvasFocus is null || canvasFocus.Value.Tile == tile)
            ? Rectangle.Intersect(projected, ClientRectangle) : Rectangle.Empty;
        var frame = visible.Width > 0 && visible.Height > 0
            ? (visible, Viewport.MapCrop(visible, projected, tile.SourceSize))
            : (Rectangle.Empty, Rectangle.Empty);
        if (tile.LastFrame == frame)
            return true;
        if (!updateThumbnail(tile.Thumbnail, frame.Item1, frame.Item2))
            return false;
        tile.LastFrame = frame;
        return true;
    }

    private string? RetryTileFrame(Tile tile)
    {
        ReleaseThumbnail(tile);
        tile.LastFrame = null;
        if (!Native.IsTarget(tile.Target) ||
            Native.DwmRegisterThumbnail(Handle, tile.Target.Handle, out nint replacement) != 0)
            return "表示の再登録に失敗しました";
        tile.Thumbnail = replacement;
        if (!RefreshSourceSize(tile))
            return "再登録後の描画元サイズを取得できませんでした";
        return UpdateTileFrame(tile) ? null : "再登録後の表示更新に失敗しました";
    }

    internal void SetView(Viewport next)
    {
        next = CanvasLayout.KeepVisibleIn(next, ClientSize, worldBounds);
        if (view == next)
            return;
        view = next;
        QueueFrame();
    }

    private void MarkInput() => inputAt = Stopwatch.GetTimestamp();

    private void SaveTimings()
    {
        using SaveFileDialog dialog = new() { Filter = "CSV ファイル|*.csv", FileName = "desktop-canvas-frames.csv" };
        if (dialog.ShowDialog() != DialogResult.OK)
            return;
        try
        {
            var header = "input_ticks,frame_begin_ticks,dwm_done_ticks,wallpaper_done_ticks,ticks_per_second";
            File.WriteAllLines(dialog.FileName, timings.Select(sample => FormattableString.Invariant(
                $"{sample.Input},{sample.Begin},{sample.Windows},{sample.Wallpaper},{Stopwatch.Frequency}")).Prepend(header));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(error.Message, "Desktop Canvas", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void QueueFrame()
    {
        if (started && !stopping && Visible && probe is null && !routingPointer && !nextFrame.Enabled)
            nextFrame.Start();
    }

    private async Task MeasureComposition()
    {
        if (probe is not null || routingPointer || stopping)
            return;
        ReturnToCanvas();
        if (stopping)
            return;
        Viewport previous = view;
        string result;
        try
        {
            using CompositionProbe diagnostic = new(workArea, Handle);
            probe = diagnostic;
            nextFrame.Stop();
            CompositionProbe.Result baseline = await RunProbe(diagnostic, CompositionProbe.Layer.Neither);
            result = $"補正なし\n{baseline.Report}";
            if (baseline.Leads != CompositionProbe.Layer.Neither && !stopping)
            {
                CompositionProbe.Result delayed = await RunProbe(diagnostic, baseline.Leads);
                string layer = baseline.Leads == CompositionProbe.Layer.Wallpaper ? "壁紙" : "窓";
                result += $"\n\n{layer}を1ステップ遅らせた場合\n{delayed.Report}";
            }
        }
        catch (InvalidOperationException error)
        {
            result = error.Message;
        }
        finally
        {
            probe = null;
            view = previous;
            if (!stopping)
            {
                Invalidate();
                QueueFrame();
            }
        }
        if (!stopping)
            MessageBox.Show(this, result, "Desktop Canvas — 合成の計測");
    }

    private async Task<CompositionProbe.Result> RunProbe(CompositionProbe diagnostic, CompositionProbe.Layer delay)
    {
        diagnostic.Reset(delay);
        view = Viewport.Home;
        Invalidate();
        if (!Render())
            throw new InvalidOperationException("計測用の窓を表示できませんでした。");
        Update();
        await Task.Delay(80);
        using CancellationTokenSource cancellation = new();
        Task<CompositionProbe.Result> read = Task.Run(() => diagnostic.Measure(cancellation.Token));
        try
        {
            for (int step = 1; step <= CompositionProbe.Steps && !stopping; step++)
            {
                await Task.Delay(20);
                if (stopping)
                    break;
                diagnostic.Input(step);
                MarkInput();
                view = Viewport.Home.Pan(step * CompositionProbe.StepPixels, 0);
                if (!Render())
                    throw new InvalidOperationException("計測中に窓の合成が中断されました。");
            }
        }
        finally
        {
            cancellation.Cancel();
            await read;
        }
        return await read;
    }

    private void ShowFrameTimings()
    {
        double mean = frameCount == 0 ? 0 : totalFrameMs / frameCount;
        MessageBox.Show(
            $"描画更新 {frameCount} 回\n1回あたり 平均 {mean:F1} ms / 最長 {slowestFrameMs:F1} ms\n" +
            "アプリが描画を処理した時間です。画面に表示されるまでの時間は含みません。",
            "Desktop Canvas — 描画処理時間", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void CheckTargets()
    {
        if (routingPointer)
            return;
        bool geometryChanged = false;
        for (int index = tiles.Count - 1; index >= 0; index--)
        {
            Tile tile = tiles[index];
            if (!Native.IsTarget(tile.Target) || !Native.IsWindowVisible(tile.Target.Handle) ||
                Native.IsIconic(tile.Target.Handle))
            {
                RemoveTile(tile);
                ShowNotice($"描画 / 実窓が閉じられたか、最小化・非表示になりました：{tile.Target.Title}");
                geometryChanged = true;
                continue;
            }
            if (canvasFocus is not null || leftPress?.Tile == tile)
                continue;
            if (!Native.TryFrame(tile.Target.Handle, out Rectangle frame))
                continue;
            if (tile.PendingResize is { } pending)
            {
                if (frame.Size == pending.Original && Stopwatch.GetElapsedTime(pending.StartedAt).TotalSeconds < 1)
                    continue;
                tile.PendingResize = null;
                geometryChanged |= RefreshSourceSize(tile);
            }
            if (tile.World.Size == frame.Size || !RefreshSourceSize(tile))
                continue;
            tile.World = new Rectangle(tile.World.Location, frame.Size);
            geometryChanged = true;
        }
        if (geometryChanged)
        {
            RefreshWorldBounds();
            QueueFrame();
        }
    }

    private void RemoveTile(Tile tile)
    {
        tiles.Remove(tile);
        if (leftPress?.Tile == tile)
        {
            leftPress = null;
            EndPan();
        }
        ReleaseThumbnail(tile);
        if (canvasFocus?.Tile == tile)
            RestoreCanvasFocus();
    }

    private static void ReleaseThumbnail(Tile tile)
    {
        if (tile.Thumbnail != 0)
            Native.DwmUnregisterThumbnail(tile.Thumbnail);
        tile.Thumbnail = 0;
    }

    private static bool RefreshSourceSize(Tile tile)
    {
        if (Native.DwmQueryThumbnailSourceSize(tile.Thumbnail, out Size size) != 0 ||
            size.Width <= 0 || size.Height <= 0)
            return false;
        tile.SourceSize = size;
        return true;
    }

    private void ReturnToCanvas()
    {
        if (stopping)
            return;
        Activate();
        QueueFrame();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        stopping = true;
        health.Stop();
        nextFrame.Stop();
        miniMap.Hide();
        recovery.Hide();
        bool restored = true;
        foreach (var (target, placement) in originals)
            if (Native.IsSameWindow(target) && !Native.SetWindowPlacement(target.Handle, placement))
                restored = false;
        originals.Clear();
        if (!restored)
            MessageBox.Show("実ウィンドウの位置を復元できませんでした。", "Desktop Canvas");
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            health.Dispose();
            nextFrame.Dispose();
            foreach (Tile tile in tiles)
                ReleaseThumbnail(tile);
            tiles.Clear();
            tray.Dispose();
            trayMenu.Dispose();
            miniMap.Dispose();
            recovery.Dispose();
            wallpaper?.Dispose();
        }
        base.Dispose(disposing);
    }

}
