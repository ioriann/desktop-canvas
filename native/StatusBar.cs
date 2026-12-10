using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;

namespace DesktopCanvas;

internal sealed class StatusBar : Form
{
    internal sealed record Services(Func<int?, bool, SoundStatus?> Audio, Action<string> OpenUri);

    private readonly FlowLayoutPanel row = new() { AutoSize = true, WrapContents = false, Padding = new(5, 3, 5, 3) };
    private readonly ToolTip tips = new();
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 1000 };
    private readonly ContextMenuStrip popup = new() { ShowImageMargin = false };
    private readonly ContextMenuStrip workspaceMenu;
    private readonly Action<string>? trace;
    private readonly Services services;
    private readonly Button input, network, clock, sound, battery;
    private StatusSnapshot status = new(new("—", 0, null), new("", false, false), null, null);
    private Rectangle workspace;
    private Rectangle surfaceBounds;
    private bool reading;
    private nint inputWindow;
    private Button? hovered;

    internal StatusBar(ContextMenuStrip workspaceMenu, Action<string>? trace = null, Services? services = null)
    {
        this.workspaceMenu = workspaceMenu;
        this.trace = trace;
        this.services = services ?? new(EndpointAudio.Access, LaunchUri);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.FromArgb(18, 21, 27);
        ForeColor = Color.FromArgb(245, 246, 250);
        Font = SystemFonts.MessageBoxFont!;
        TopMost = true;
        AccessibleName = "DCA ステータスバー";
        Controls.Add(row);

        AddButton("workspace", "", "DCA メニュー", ShowWorkspaceMenu);
        input = AddButton("input", "—", "入力モード", ShowInput);
        network = AddButton("network", "", "ネットワーク", ShowNetwork);
        sound = AddButton("sound", "", "音量", ShowSound);
        battery = AddButton("battery", "", "バッテリー", ShowBattery);
        battery.Padding = new(22, 0, 3, 0);
        battery.Visible = false;
        clock = AddButton("clock", "", "カレンダー", ShowCalendar);
        popup.Closed += (_, args) => trace?.Invoke($"popup closed reason={args.CloseReason}");
        popup.ItemClicked += (_, _) => trace?.Invoke("popup item");
        workspaceMenu.ItemClicked += (_, _) => trace?.Invoke("workspace menu item");
        refresh.Tick += async (_, _) => await RefreshStatus();
        DpiChanged += (_, _) => BeginInvoke(Arrange);
        UpdateClock();
    }

    protected override bool ShowWithoutActivation => true;
    internal ContextMenuStrip Popup => popup;
    internal ContextMenuStrip WorkspaceMenu => workspaceMenu;
    internal nint InputWindow => inputWindow;

    internal void SetInputWindow(nint window) => inputWindow = window;

    internal bool OwnsPopup(nint window) => window != 0 &&
        ((popup.IsHandleCreated && popup.Handle == window) ||
         (workspaceMenu.IsHandleCreated && workspaceMenu.Handle == window));

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= 0x08000000 | 0x00080000; // WS_EX_NOACTIVATE | WS_EX_LAYERED
            return parameters;
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0021) // WM_MOUSEACTIVATE
            message.Result = 3; // MA_NOACTIVATE
        else
            base.WndProc(ref message);
    }

    internal void Place(Rectangle area)
    {
        workspace = area;
        Arrange();
    }

    protected override async void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (IsDisposed || Disposing)
            return;
        trace?.Invoke(Visible ? "bar shown" : "bar hidden");
        if (Visible)
        {
            Arrange();
            refresh.Start();
            await RefreshStatus();
        }
        else
        {
            refresh.Stop();
            hovered = null;
            popup.Close();
        }
    }

    private Button AddButton(string name, string text, string label, Action<Button> click)
    {
        Button button = new StatusButton();
        button.Name = name;
        button.Text = text;
        button.AccessibleName = label;
        button.Font = Font;
        button.AutoSize = true;
        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        button.MinimumSize = new(32, 26);
        button.Margin = new(1, 0, 1, 0);
        button.Padding = new(3, 0, 3, 0);
        button.FlatStyle = FlatStyle.Flat;
        button.BackColor = BackColor;
        button.ForeColor = ForeColor;
        button.UseVisualStyleBackColor = false;
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(48, 54, 65);
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(62, 68, 82);
        button.Click += (_, _) => click(button);
        button.MouseEnter += (_, _) => { hovered = button; Render(); };
        button.MouseLeave += (_, _) => { hovered = null; Render(); };
        tips.SetToolTip(button, label);
        row.Controls.Add(button);
        return button;
    }

    private void Arrange()
    {
        if (!Visible || workspace.IsEmpty)
            return;
        int gap = LogicalToDeviceUnits(8);
        Size size = row.PreferredSize;
        surfaceBounds = new Rectangle(
            new Point(Math.Max(workspace.Left, workspace.Right - size.Width - gap), workspace.Top + gap), size);
        Render();
    }

    private void Render()
    {
        if (!Visible || !IsHandleCreated || surfaceBounds.IsEmpty)
            return;
        // Present the frame and its bounds together so Windows never displays an old frame in new bounds.
        bool presented = StatusSurface.Present(Handle, surfaceBounds.Location, surfaceBounds.Size, DrawStatus);
        trace?.Invoke(presented ? $"bar render {surfaceBounds.Width}x{surfaceBounds.Height}" : "bar render failed");
    }

    internal void DrawStatus(Graphics graphics)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using Brush hitArea = new SolidBrush(Color.FromArgb(2, 20, 22, 26));
        foreach (Button button in row.Controls.OfType<Button>().Where(button => button.Visible))
        {
            Rectangle bounds = button.Bounds;
            bounds.Offset(row.Location);
            // Nonzero alpha keeps the whole button clickable while the gaps pass clicks through.
            graphics.FillRectangle(hitArea, bounds);
            Color ink = button == hovered ? Color.White : Color.FromArgb(239, 243, 248);
            if (button.Name is "input" or "clock" or "battery")
            {
                using GraphicsPath text = new();
                using StringFormat centered = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                if (button == battery)
                {
                    int offset = LogicalToDeviceUnits(20);
                    bounds.X += offset;
                    bounds.Width -= offset;
                }
                text.AddString(button.Text, Font.FontFamily, (int)Font.Style, Font.SizeInPoints * DeviceDpi / 72f,
                    bounds, centered);
                using Pen outline = new(Color.FromArgb(185, 12, 15, 21), 1.5f * DeviceDpi / 96f) { LineJoin = LineJoin.Round };
                using Brush fill = new SolidBrush(ink);
                graphics.DrawPath(outline, text);
                graphics.FillPath(fill, text);
            }
            if (button == battery || button == sound || button == network || button.Name == "workspace")
            {
                var transform = graphics.Save();
                float center = button == battery ? bounds.Left - LogicalToDeviceUnits(8) : bounds.Left + bounds.Width / 2f;
                graphics.TranslateTransform(center, bounds.Top + bounds.Height / 2f);
                graphics.ScaleTransform(DeviceDpi / 96f, DeviceDpi / 96f);
                DrawIcon(graphics, button.Name, ink);
                graphics.Restore(transform);
            }
        }
    }

    private void UpdateClock()
    {
        DateTime now = DateTime.Now;
        clock.Text = now.ToString("M/d (ddd)  H:mm", CultureInfo.CurrentCulture);
        tips.SetToolTip(clock, now.ToString("D", CultureInfo.CurrentCulture));
    }

    private async Task RefreshStatus()
    {
        string previousTime = clock.Text;
        UpdateClock();
        if (clock.Text != previousTime)
            Arrange();
        if (reading)
            return;
        reading = true;
        try
        {
            nint source = InputWindow;
            StatusSnapshot next = await Task.Run(() => StatusSnapshot.Read(source, services.Audio(null, false)));
            if (!IsDisposed && Visible)
            {
                if (source != InputWindow)
                    next = next with { Input = status.Input };
                if (next == status)
                    return;
                trace?.Invoke("status snapshot changed");
                status = next;
                input.Text = status.Input.Label;
                tips.SetToolTip(network, status.Network.Name);
                ShowSoundStatus(status.Sound);
                battery.Visible = status.Battery.HasValue;
                if (status.Battery is BatteryStatus power)
                {
                    battery.Text = power.Percent is int percent ? $"{percent}%" : "—";
                    tips.SetToolTip(battery, DescribePower(power));
                }
                Arrange();
            }
        }
        finally
        {
            reading = false;
        }
    }

    private void ShowInput(Button button)
    {
        nint target = InputWindow;
        ResetPopup();
        var toggle = popup.Items.Add("日本語入力と直接入力を切り替える", null, async (_, _) =>
        {
            await Task.Run(() => InputStatus.Read(target).Toggle());
            if (!IsDisposed && Visible)
                await RefreshStatus();
        });
        toggle.Enabled = status.Input.IsOpen.HasValue;
        popup.Items.Add("入力方式の切り替え  Win + Space").Enabled = false;
        popup.Items.Add("言語と地域の設定", null, (_, _) => OpenSettings("regionlanguage"));
        ShowBelow(popup, button);
    }

    private void ShowSoundStatus(SoundStatus? audio)
    {
        tips.SetToolTip(sound, audio is not SoundStatus value ? "出力デバイスなし" :
            value.Muted ? $"ミュート中（{value.Percent}%）" : $"音量 {value.Percent}%");
    }

    private void ShowNetwork(Button button)
    {
        ResetPopup();
        popup.Items.Add(status.Network.Name.Length == 0 ? "接続状態を取得中" : status.Network.Name).Enabled = false;
        popup.Items.Add("利用できるネットワーク", null, (_, _) => OpenUri("ms-availablenetworks:"));
        popup.Items.Add("ネットワークとインターネット設定", null, (_, _) => OpenSettings("network"));
        ShowBelow(popup, button);
    }

    private void ShowSound(Button button)
    {
        ResetPopup();
        if (status.Sound is SoundStatus audio)
        {
            ToolStripMenuItem mute = new(audio.Muted ? "ミュートを解除" : "ミュート");
            mute.Click += (_, _) =>
            {
                SoundStatus? updated = services.Audio(null, true);
                status = status with { Sound = updated };
                ShowSoundStatus(updated);
                Render();
            };
            popup.Items.Add(mute);
            TrackBar slider = new() { Minimum = 0, Maximum = 100, Value = Math.Clamp(audio.Percent, 0, 100),
                TickStyle = TickStyle.None, AccessibleName = "出力音量", AutoSize = false, Size = new(184, 30) };
            slider.Scroll += (_, _) =>
            {
                SoundStatus? updated = services.Audio(slider.Value, false);
                status = status with { Sound = updated };
                ShowSoundStatus(updated);
                Render();
            };
            popup.Items.Add(new ToolStripControlHost(slider));
        }
        else
            popup.Items.Add("出力デバイスなし").Enabled = false;
        popup.Items.Add("サウンド設定", null, (_, _) => OpenSettings("sound"));
        ShowBelow(popup, button);
    }

    private static string DescribePower(BatteryStatus battery) =>
        $"{(battery.Charging ? "充電中" : battery.PluggedIn ? "電源に接続中" : "バッテリー駆動")}"
        + (battery.Percent is int percent ? $" · {percent}%" : "");

    private void ShowBattery(Button button)
    {
        ResetPopup();
        if (status.Battery is BatteryStatus power)
            popup.Items.Add(DescribePower(power)).Enabled = false;
        popup.Items.Add("電源とバッテリー設定", null, (_, _) => OpenSettings("powersleep"));
        ShowBelow(popup, button);
    }

    private void ShowCalendar(Button button)
    {
        ResetPopup();
        popup.Items.Add(new ToolStripControlHost(new MonthCalendar { MaxSelectionCount = 1 }));
        popup.Items.Add("日付と時刻の設定", null, (_, _) => OpenSettings("dateandtime"));
        ShowBelow(popup, button);
    }

    private void ResetPopup()
    {
        popup.Close();
        while (popup.Items.Count != 0)
            popup.Items[0].Dispose();
    }

    private void ShowWorkspaceMenu(Button button) => ShowBelow(workspaceMenu, button);

    private void ShowBelow(ContextMenuStrip menu, Button button)
    {
        trace?.Invoke($"popup open {button.Name}");
        menu.Show(button.PointToScreen(new Point(button.Width, button.Height + 4)), ToolStripDropDownDirection.BelowLeft);
    }

    private void OpenSettings(string page) => OpenUri("ms-settings:" + page);

    private void OpenUri(string uri)
    {
        trace?.Invoke("open Windows settings");
        try
        {
            services.OpenUri(uri);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(this, "Windowsの設定を開けませんでした。", "Desktop Canvas");
        }
    }

    private static void LaunchUri(string uri)
    {
        using Process? settings = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            refresh.Dispose();
            tips.Dispose();
            popup.Dispose();
        }
        base.Dispose(disposing);
    }

    private void DrawIcon(Graphics graphics, string name, Color ink)
    {
        using GraphicsPath shape = new();
        switch (name)
        {
            case "workspace":
                foreach (int x in new[] { -5, 0, 5 })
                    shape.AddEllipse(x - .7f, -.7f, 1.4f, 1.4f);
                break;
            case "network" when status.Network.Connected && !status.Network.Wireless:
                shape.AddArc(-7, -6, 4, 4, 180, 90);
                shape.AddArc(3, -6, 4, 4, 270, 90);
                shape.AddArc(3, 0, 4, 4, 0, 90);
                shape.AddArc(-7, 0, 4, 4, 90, 90);
                shape.CloseFigure();
                shape.StartFigure();
                shape.AddLine(-3, 7, 3, 7);
                break;
            case "network":
                foreach (int radius in new[] { 10, 7, 4 })
                {
                    shape.StartFigure();
                    shape.AddArc(-radius, 6 - radius, radius * 2, radius * 2, -135, 90);
                }
                shape.AddEllipse(-.65f, 5, 1.3f, 1.3f);
                if (!status.Network.Connected)
                {
                    shape.StartFigure();
                    shape.AddLine(-7, -5, 7, 7);
                }
                break;
            case "sound":
                shape.AddPolygon([new PointF(-7.5f, -2.5f), new PointF(-4.5f, -2.5f), new PointF(-1, -5.5f),
                    new PointF(-1, 5.5f), new PointF(-4.5f, 2.5f), new PointF(-7.5f, 2.5f)]);
                shape.StartFigure();
                if (status.Sound is { Muted: false, Percent: > 0 })
                {
                    shape.AddArc(-2.5f, -4, 8, 8, -50, 100);
                    shape.StartFigure();
                    shape.AddArc(-4, -7, 14, 14, -45, 90);
                }
                else
                {
                    shape.AddLine(3, -2, 7, 2);
                    shape.StartFigure();
                    shape.AddLine(7, -2, 3, 2);
                }
                break;
            case "battery":
                shape.AddArc(-9, -4.5f, 5, 5, 180, 90);
                shape.AddArc(2, -4.5f, 5, 5, 270, 90);
                shape.AddArc(2, -.5f, 5, 5, 0, 90);
                shape.AddArc(-9, -.5f, 5, 5, 90, 90);
                shape.CloseFigure();
                shape.StartFigure();
                shape.AddLine(9.5f, -1.5f, 9.5f, 1.5f);
                break;
        }

        using Pen shadow = new(Color.FromArgb(190, 12, 15, 21), 3.5f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using Pen line = new(ink, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        graphics.DrawPath(shadow, shape);
        graphics.DrawPath(line, shape);
        if (name == "battery" && status.Battery is { Percent: int level } power && level > 0)
        {
            using Pen charge = new(power.PluggedIn ? Color.FromArgb(147, 232, 183) : ink, 3.2f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
            graphics.DrawLine(charge, -6, 0, -6 + 10f * level / 100, 0);
        }
    }

    private sealed class StatusButton : Button
    {
        internal StatusButton()
        {
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
        }
    }
}
