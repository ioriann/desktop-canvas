using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace DesktopCanvas;

internal sealed class MiniMap : Form
{
    internal readonly record struct WindowShape(RectangleF Bounds, RectangleF? Reference = null, Icon? Icon = null);
    internal enum HomeMenuStage { ButtonDown, BeforeOpen, Opened, AfterOpen, Closed }

    private readonly Action<PointF> jump;
    private readonly Action<PointF>? panViewport;
    private readonly Action<RectangleF>? frameSelection;
    private readonly Action<int>? zoom;
    private readonly ToolTip tip = new();
    private readonly ContextMenuStrip? homeMenu;
    private readonly System.Windows.Forms.Timer escape = new() { Interval = 25 };
    private readonly string? mode;
    private readonly Font caption = new("Yu Gothic UI", 9F);
    private Viewport map;
    private Rectangle world;
    private RectangleF viewport;
    private WindowShape[] windows = [];
    private float scale;
    private (MouseButtons Button, Point Start, Viewport Projection, RectangleF Bounds, PointF? Center)? press;
    private RectangleF selection;
    private bool dragging;
    private bool interactive => frameSelection is not null;
    private Rectangle MapArea => Rectangle.FromLTRB(6, 31, ClientSize.Width - 6, ClientSize.Height - 17);
    internal RectangleF MapBounds => map.Project((RectangleF)world);
    internal RectangleF ViewportBounds => map.Project(viewport);
    internal IEnumerable<RectangleF> WindowBounds =>
        windows.Select(window => map.Project(window.Bounds));
    internal IEnumerable<RectangleF> ReferenceBounds =>
        windows.Where(window => window.Reference.HasValue).Select(window => map.Project(window.Reference.GetValueOrDefault()));
    internal ContextMenuStrip? HomeMenu => homeMenu;

    internal MiniMap(Rectangle workArea, Action<PointF> jump, Action? exit = null, string? mode = null,
        Action<RectangleF>? frameSelection = null, Action<int>? zoom = null,
        Action? goHome = null, Action? saveHome = null, Action<PointF>? panViewport = null,
        Action<HomeMenuStage>? homeMenuStage = null, Action? leaveFullscreen = null, Action? addWindows = null)
    {
        this.jump = jump;
        this.panViewport = panViewport;
        this.frameSelection = frameSelection;
        this.zoom = zoom;
        this.mode = mode;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        Size = new Size(addWindows is not null && leaveFullscreen is not null ? 255 : 228, 150);
        Location = new Point(workArea.Right - Width - 7, workArea.Bottom - Height - 7);
        BackColor = Color.FromArgb(12, 12, 13);
        Opacity = .88;
        AccessibleName = "キャンバス地図";
        escape.Tick += (_, _) =>
        {
            if ((GetAsyncKeyState((int)Keys.Escape) & 0x8000) != 0)
                CancelSelection();
        };
        if (exit is not null)
            AddButton("exit", "終了", ClientSize.Width - 30, exit);
        if (leaveFullscreen is not null)
            AddButton("leaveFullscreen", "全画面を解除", ClientSize.Width - 84, leaveFullscreen);
        if (addWindows is not null)
        {
            int offset = leaveFullscreen is null ? 84 : 111;
            AddButton("addWindows", "AoDを追加", ClientSize.Width - offset, addWindows);
        }
        if (goHome is not null)
        {
            Button home = AddButton("home", "ホームポジションに戻る", ClientSize.Width - 57, goHome);
            if (saveHome is not null)
            {
                homeMenu = new ContextMenuStrip();
                homeMenu.Items.Add("現在の位置と倍率をホームに設定", null, (_, _) => saveHome());
                home.MouseDown += (_, e) =>
                {
                    if (e.Button == MouseButtons.Right && home.ClientRectangle.Contains(e.Location))
                        homeMenuStage?.Invoke(HomeMenuStage.ButtonDown);
                };
                home.MouseUp += (_, e) =>
                {
                    if (e.Button != MouseButtons.Right || !home.ClientRectangle.Contains(e.Location))
                        return;
                    homeMenuStage?.Invoke(HomeMenuStage.BeforeOpen);
                    BeginInvoke(() =>
                    {
                        if (!IsDisposed && Visible)
                            homeMenu.Show(home, new Point(0, home.Height));
                    });
                };
                homeMenu.Opened += (_, _) =>
                {
                    homeMenuStage?.Invoke(HomeMenuStage.Opened);
                    BeginInvoke(() =>
                    {
                        if (!IsDisposed && homeMenu.Visible)
                            homeMenuStage?.Invoke(HomeMenuStage.AfterOpen);
                    });
                };
                homeMenu.Closed += (_, _) => homeMenuStage?.Invoke(HomeMenuStage.Closed);
            }
        }
    }

    private Button AddButton(string action, string label, int left, Action click)
    {
        MapButton button = new(action)
        {
            Name = action, AccessibleName = label, Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Bounds = new Rectangle(left, 4, 25, 24), BackColor = Color.FromArgb(28, 28, 31),
            ForeColor = Color.WhiteSmoke, FlatStyle = FlatStyle.Flat, TabStop = false,
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(54, 54, 58);
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(72, 72, 77);
        button.Click += (_, _) => click();
        button.MouseWheel += (_, e) => Zoom(e);
        tip.SetToolTip(button, label);
        Controls.Add(button);
        return button;
    }

    protected override bool ShowWithoutActivation => true;

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0021) // WM_MOUSEACTIVATE
            message.Result = 3;   // MA_NOACTIVATE
        else
            base.WndProc(ref message);
    }

    internal void Present(Rectangle worldBounds, IEnumerable<Rectangle> windows, Viewport view, Size screen) =>
        PresentLayout(worldBounds, windows.Select(bounds => new WindowShape(bounds)), view, screen);

    internal void PresentLayout(Rectangle worldBounds, IEnumerable<WindowShape> windows, Viewport view, Size screen)
    {
        WindowShape[] nextWindows = windows as WindowShape[] ?? windows.ToArray();
        RectangleF nextViewport = view.VisibleWorld(screen);
        bool scaleChanged = scale != view.Scale;
        bool boundsChanged = world != worldBounds;
        if (!scaleChanged && !boundsChanged && viewport == nextViewport &&
            this.windows.AsSpan().SequenceEqual(nextWindows))
            return;

        scale = view.Scale;
        world = worldBounds;
        this.windows = nextWindows;
        viewport = nextViewport;
        if (boundsChanged)
            map = CanvasLayout.Fit(world, MapArea);
        if (scaleChanged)
            Invalidate();
        else
            Invalidate(Rectangle.FromLTRB(0, MapArea.Top, ClientSize.Width, ClientSize.Height));
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (ClientSize.Width < 20 || ClientSize.Height < 50)
            return;
        using GraphicsPath corners = new();
        const int diameter = 20;
        corners.AddArc(0, 0, diameter, diameter, 180, 90);
        corners.AddArc(ClientSize.Width - diameter, 0, diameter, diameter, 270, 90);
        corners.AddArc(ClientSize.Width - diameter, ClientSize.Height - diameter, diameter, diameter, 0, 90);
        corners.AddArc(0, ClientSize.Height - diameter, diameter, diameter, 90, 90);
        corners.CloseFigure();
        Region? previous = Region;
        Region = new Region(corners);
        previous?.Dispose();
        if (!world.IsEmpty)
            map = CanvasLayout.Fit(world, MapArea);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using SolidBrush ground = new(Color.FromArgb(25, 25, 29));
        using SolidBrush window = new(Color.FromArgb(83, 121, 133));
        using Pen outline = new(Color.FromArgb(255, 218, 117), 2F);
        using Pen reference = new(Color.White) { DashStyle = DashStyle.Dash };
        Graphics g = e.Graphics;
        string title = $"DCA {Program.BuildVersion.Replace("0.3.0-", "", StringComparison.Ordinal)}";
        g.DrawString(interactive ? $"{scale * 100:0.#}%   {title}" : $"{title} · キャンバス地図",
            caption, Brushes.White, 7, 8);
        if (world.IsEmpty)
            return;
        g.FillRectangle(ground, MapBounds);
        var clip = g.Save();
        g.SetClip(MapBounds, CombineMode.Intersect);
        foreach (WindowShape shape in windows)
        {
            RectangleF bounds = map.Project(shape.Bounds);
            g.FillRectangle(window, bounds);
            if (interactive)
                DrawWindowIcon(g, shape.Icon ?? SystemIcons.Application, bounds);
        }
        foreach (RectangleF bounds in ReferenceBounds)
            g.DrawRectangle(reference, bounds.X, bounds.Y, bounds.Width, bounds.Height);
        RectangleF current = ViewportBounds;
        g.DrawRectangle(outline, current.X, current.Y, current.Width, current.Height);
        if (dragging && !selection.IsEmpty)
        {
            using SolidBrush fill = new(Color.FromArgb(80, 108, 200, 248));
            using Pen border = new(Color.FromArgb(130, 217, 255));
            g.FillRectangle(fill, selection);
            g.DrawRectangle(border, selection.X, selection.Y, selection.Width, selection.Height);
        }
        g.Restore(clip);
        if (mode is not null)
            g.DrawString(mode, caption, Brushes.White, 7, ClientSize.Height - 16);
        else if (windows.Any(window => window.Reference.HasValue))
            g.DrawString("塗り：実窓　白い点線：基準", caption, Brushes.White, 7, ClientSize.Height - 16);
    }

    private static void DrawWindowIcon(Graphics graphics, Icon icon, RectangleF bounds)
    {
        int size = Math.Min(18, (int)Math.Min(bounds.Width, bounds.Height) - 4);
        if (size < 10)
            return;
        graphics.DrawIcon(icon, new Rectangle((int)(bounds.X + (bounds.Width - size) / 2),
            (int)(bounds.Y + (bounds.Height - size) / 2), size, size));
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (interactive || e.Button != MouseButtons.Left || world.IsEmpty)
            return;
        if (MapBounds.Contains(e.Location))
            jump(map.Unproject(e.Location));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!interactive || press is not null || e.Button is not (MouseButtons.Left or MouseButtons.Right) ||
            world.IsEmpty || !MapBounds.Contains(e.Location))
            return;
        PointF? center = e.Button == MouseButtons.Left && ViewportBounds.Contains(e.Location)
            ? new PointF(viewport.Left + viewport.Width / 2, viewport.Top + viewport.Height / 2) : null;
        press = (e.Button, e.Location, map, MapBounds, center);
        Capture = true;
        escape.Start();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        UpdateGesture(e.Location);
    }

    private void UpdateGesture(Point pointer)
    {
        if (press is not { } start)
            return;
        Size threshold = SystemInformation.DragSize;
        if (!dragging && Math.Abs(start.Start.X - pointer.X) <= threshold.Width / 2 &&
            Math.Abs(start.Start.Y - pointer.Y) <= threshold.Height / 2)
            return;
        dragging = true;
        if (start.Button == MouseButtons.Left)
        {
            if (start.Center is { } center)
                panViewport?.Invoke(new PointF(center.X + (pointer.X - start.Start.X) / start.Projection.Scale,
                    center.Y + (pointer.Y - start.Start.Y) / start.Projection.Scale));
            return;
        }
        PointF end = new(Math.Clamp(pointer.X, start.Bounds.Left, start.Bounds.Right),
            Math.Clamp(pointer.Y, start.Bounds.Top, start.Bounds.Bottom));
        selection = RectangleF.FromLTRB(Math.Min(start.Start.X, end.X), Math.Min(start.Start.Y, end.Y),
            Math.Max(start.Start.X, end.X), Math.Max(start.Start.Y, end.Y));
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (press is not { } start || e.Button != start.Button)
            return;
        UpdateGesture(e.Location);
        bool moved = dragging;
        RectangleF selected = selection;
        CancelSelection();
        if (!moved && start.Button == MouseButtons.Left)
            jump(start.Projection.Unproject(start.Start));
        else if (start.Button == MouseButtons.Right && selected.Width > 0 && selected.Height > 0)
        {
            PointF first = start.Projection.Unproject(selected.Location);
            PointF last = start.Projection.Unproject(new PointF(selected.Right, selected.Bottom));
            frameSelection?.Invoke(RectangleF.FromLTRB(first.X, first.Y, last.X, last.Y));
        }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && press is not null)
            CancelSelection();
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (keyData != Keys.Escape || press is null)
            return base.ProcessCmdKey(ref message, keyData);
        CancelSelection();
        return true;
    }

    private void CancelSelection()
    {
        press = null;
        dragging = false;
        selection = RectangleF.Empty;
        escape.Stop();
        Capture = false;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        Zoom(e);
        base.OnMouseWheel(e);
    }

    private void Zoom(MouseEventArgs e)
    {
        if (zoom is null)
            return;
        if (e is HandledMouseEventArgs handled)
            handled.Handled = true;
        if (press is null && e.Delta != 0)
            zoom(e.Delta);
    }

    private sealed class MapButton(string action) : Button
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TranslateTransform(Width / 2f, Height / 2f);
            using Pen pen = new(ForeColor, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            if (action == "home")
                e.Graphics.DrawLines(pen, [new Point(-7, -1), new(-7, 6), new(-2, 6),
                    new(-2, 1), new(2, 1), new(2, 6), new(7, 6), new(7, -1), new(0, -7), new(-7, -1)]);
            else if (action == "addWindows")
            {
                e.Graphics.DrawLine(pen, -6, 0, 6, 0);
                e.Graphics.DrawLine(pen, 0, -6, 0, 6);
            }
            else if (action == "leaveFullscreen")
            {
                e.Graphics.DrawLines(pen, [new Point(-7, -3), new(-3, -3), new(-3, -7)]);
                e.Graphics.DrawLines(pen, [new Point(7, -3), new(3, -3), new(3, -7)]);
                e.Graphics.DrawLines(pen, [new Point(-7, 3), new(-3, 3), new(-3, 7)]);
                e.Graphics.DrawLines(pen, [new Point(7, 3), new(3, 3), new(3, 7)]);
            }
            else
            {
                e.Graphics.DrawArc(pen, -6, -6, 12, 12, -52, 284);
                e.Graphics.DrawLine(pen, 0, -7, 0, -1);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (press is not null)
                CancelSelection();
            escape.Dispose();
            tip.Dispose();
            homeMenu?.Dispose();
            caption.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32")]
    private static extern short GetAsyncKeyState(int key);
}
