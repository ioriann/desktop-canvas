namespace DesktopCanvas;

internal static class ScaledInput
{
    internal static async Task<string?> Forward(Form canvas, Native.Candidate target, Point start, Point finish,
        MouseButtons button, int wheel)
    {
        Rectangle patch = Rectangle.FromLTRB(
            Math.Min(start.X, finish.X), Math.Min(start.Y, finish.Y),
            Math.Max(start.X, finish.X) + 1, Math.Max(start.Y, finish.Y) + 1);
        patch.Inflate(2, 2);
        Rectangle surface = canvas.RectangleToScreen(canvas.ClientRectangle);
        Point cursor = Cursor.Position;
        if (!surface.Contains(patch) || !surface.Contains(cursor))
            return "入力先の座標が DCA の作業領域外です";
        if (canvas.Region is not null)
            return "入力用の表示範囲を準備できませんでした";
        if (!Native.IsTarget(target))
            return "対象窓の確認に失敗しました";
        List<nint> before = button == MouseButtons.Right ? Native.BrowserPopups(target) : [];

        using Bitmap pixels = new(patch.Width, patch.Height);
        bool sent = false;
        try
        {
            using (Graphics graphics = Graphics.FromImage(pixels))
                graphics.CopyFromScreen(patch.Location, Point.Empty, patch.Size);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return "入力中に表示する画面を取得できませんでした";
        }

        // The shield preserves the canvas pixels while Windows hit-tests the
        // verified source window through the temporary aperture.
        using Shield shield = new(patch, pixels);
        shield.Show(canvas);
        shield.Update();
        if (Native.DwmFlush() != 0)
            return "入力中の表示の更新に失敗しました";
        if (!Native.TryActivate(target))
            return "実窓のアクティブ化に失敗しました";

        Rectangle local = canvas.RectangleToClient(patch);
        using Region aperture = new(canvas.ClientRectangle);
        aperture.Exclude(local);
        canvas.Capture = false;
        try
        {
            canvas.Region = aperture;
            Point middle = new(start.X + (finish.X - start.X) / 2, start.Y + (finish.Y - start.Y) / 2);
            if (!Native.OwnsPoint(target, start) || !Native.OwnsPoint(target, finish) ||
                !Native.OwnsPoint(target, middle))
                return "入力先が選択した実窓と一致しませんでした";
            sent = Native.TrySendPointer(SystemInformation.VirtualScreen, start, finish, button, wheel, cursor);
            if (sent)
                await Task.Delay(24);
        }
        finally
        {
            if (!canvas.IsDisposed)
            {
                canvas.Region = null;
                canvas.Invalidate(local);
                canvas.Update();
                Native.DwmFlush();
            }
        }
        if (sent && button == MouseButtons.Right && !canvas.IsDisposed)
            foreach (nint menu in Native.BrowserPopups(target))
                if (!before.Contains(menu) && Native.TryAlignPopup(menu, surface, start, cursor))
                    break;
        return sent ? null : "マウス入力の送信に失敗しました";
    }

    private sealed class Shield : Form
    {
        private readonly Bitmap pixels;

        internal Shield(Rectangle bounds, Bitmap pixels)
        {
            this.pixels = pixels;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            Opacity = 254d / 255;
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams settings = base.CreateParams;
                settings.ExStyle |= 0x20 | 0x08000000; // WS_EX_TRANSPARENT | WS_EX_NOACTIVATE
                return settings;
            }
        }

        protected override void OnPaint(PaintEventArgs e) => e.Graphics.DrawImageUnscaled(pixels, Point.Empty);
    }
}
