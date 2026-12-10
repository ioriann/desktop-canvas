namespace DesktopCanvas;

internal sealed class CanvasRecovery : Form
{
    private readonly Button restore = new() { Text = "最大化を解除", Dock = DockStyle.Fill };
    private readonly Label status = new()
    {
        Dock = DockStyle.Bottom, Height = 48, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.White,
        BackColor = Color.FromArgb(35, 47, 55),
    };
    private readonly System.Windows.Forms.Timer timeout = new() { Interval = 8000 };
    private readonly Rectangle workArea;

    internal CanvasRecovery(Rectangle workArea, Action restoreView)
    {
        this.workArea = workArea;
        Text = "DCA — 最大化の解除と入力状態";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Controls.Add(restore);
        Controls.Add(status);
        restore.Click += (_, _) => restoreView();
        timeout.Tick += (_, _) =>
        {
            timeout.Stop();
            status.Visible = false;
            Arrange();
        };
    }

    protected override bool ShowWithoutActivation => true;

    internal void Present(Form canvas, bool focused, string? message = null)
    {
        restore.Visible = focused;
        status.Visible = message is not null;
        status.Text = message ?? "";
        timeout.Stop();
        if (message is not null)
            timeout.Start();
        if (focused || message is not null)
        {
            // Controls report Visible=false while their parent is hidden.
            Position(focused ? 36 : 0, message is null ? 0 : status.Height);
            if (!Visible)
                Show(canvas);
        }
        else
            Hide();
    }

    private void Arrange()
    {
        if (!restore.Visible && !status.Visible)
            Hide();
        else
            Position(restore.Visible ? 36 : 0, status.Visible ? status.Height : 0);
    }

    private void Position(int buttonHeight, int statusHeight)
    {
        int width = statusHeight > 0 ? Math.Min(408, workArea.Width - 24) : 132;
        Bounds = new Rectangle(workArea.Right - width - 12, workArea.Top + 12, width, buttonHeight + statusHeight);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            timeout.Dispose();
        base.Dispose(disposing);
    }
}
