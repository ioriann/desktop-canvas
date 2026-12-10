using System.Diagnostics;

namespace DesktopCanvas;

internal sealed class CompositionProbe : IDisposable
{
    internal const int Steps = 30;
    internal const int StepPixels = 4;
    private const int MarkerWidth = 16;
    private static readonly Color WallpaperColor = Color.FromArgb(11, 241, 210);
    private static readonly Color WindowColor = Color.FromArgb(245, 13, 207);
    private readonly Form source;
    private readonly Rectangle sampleArea;
    private readonly Rectangle wallpaperMarker;
    private readonly Rectangle windowMarker;
    private readonly nint thumbnail;
    private readonly long[] inputTicks = new long[Steps + 1];
    private Layer delayedLayer;

    internal enum Layer { Neither, Wallpaper, Window }
    internal sealed record Result(string Report, Layer Leads = Layer.Neither);

    internal CompositionProbe(Rectangle workArea, nint destination)
    {
        int x = workArea.Width / 4, y = workArea.Height / 3;
        wallpaperMarker = new(x, y, MarkerWidth, MarkerWidth);
        windowMarker = new(x, y + 26, MarkerWidth, MarkerWidth);
        sampleArea = new(workArea.X + x - 4, workArea.Y + y + MarkerWidth / 2,
            Steps * StepPixels + MarkerWidth + 8, 27);
        source = new MarkerWindow
        {
            Bounds = new(workArea.X + x, workArea.Y + windowMarker.Y, MarkerWidth, MarkerWidth),
            BackColor = WindowColor,
        };
        source.Show();
        source.Update();
        if (Native.DwmRegisterThumbnail(destination, source.Handle, out thumbnail) != 0)
        {
            source.Dispose();
            throw new InvalidOperationException("計測用の窓を合成できませんでした。");
        }
    }

    internal void Input(int step) => inputTicks[step] = Stopwatch.GetTimestamp();

    internal void Reset(Layer delay)
    {
        delayedLayer = delay;
        Array.Clear(inputTicks);
    }

    private Viewport ShiftIfDelayed(Viewport view, Layer layer) =>
        delayedLayer == layer && view.X >= StepPixels ? view.Pan(-StepPixels, 0) : view;

    internal bool Submit(Viewport view) => Native.UpdateThumbnail(thumbnail,
        ShiftIfDelayed(view, Layer.Window).Project(windowMarker),
        new Rectangle(Point.Empty, windowMarker.Size));

    internal void Paint(Graphics graphics, Viewport view)
    {
        // Use an opaque strip so the screen test can identify the exact markers.
        graphics.FillRectangle(Brushes.Black,
            wallpaperMarker.X - 4, wallpaperMarker.Y - 4, sampleArea.Width, 52);
        using SolidBrush brush = new(WallpaperColor);
        graphics.FillRectangle(brush, ShiftIfDelayed(view, Layer.Wallpaper).Project(wallpaperMarker));
    }

    internal Result Measure(CancellationToken cancellation)
    {
        using Bitmap capture = new(sampleArea.Width, sampleArea.Height);
        using Graphics graphics = Graphics.FromImage(capture);
        List<(long Time, int Wallpaper, int Window)> samples = [];
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                graphics.CopyFromScreen(sampleArea.Location, Point.Empty, sampleArea.Size, CopyPixelOperation.SourceCopy);
                int wallpaper = FindMarker(capture, 0, WallpaperColor);
                int window = FindMarker(capture, 26, WindowColor);
                if (wallpaper >= 0 && window >= 0)
                    samples.Add((Stopwatch.GetTimestamp(), wallpaper, window));
                cancellation.WaitHandle.WaitOne(6);
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new("画面上の計測マーカーを取得できませんでした。");
        }

        int moving = 0, wallpaperLeads = 0, windowLeads = 0, maximum = 0;
        HashSet<int> wallpaperSteps = [], windowSteps = [];
        List<double> wallLatency = [], windowLatency = [];
        foreach (var (time, wallpaper, window) in samples)
        {
            if (wallpaper == 0 && window == 0)
                continue;
            moving++;
            int difference = wallpaper - window;
            if (difference > 1) wallpaperLeads++;
            if (difference < -1) windowLeads++;
            maximum = Math.Max(maximum, Math.Abs(difference));
            RecordLatency(wallpaper, time, wallpaperSteps, wallLatency);
            RecordLatency(window, time, windowSteps, windowLatency);
        }
        if (moving < 10 || wallLatency.Count < 5 || windowLatency.Count < 5)
            return new("表示されたマーカーを十分に取得できませんでした。計測中はキャンバスの上に別の窓を重ねないでください。");

        Layer leads = Layer.Neither;
        if (wallpaperLeads >= 4 && wallpaperLeads > 2 * windowLeads)
            leads = Layer.Wallpaper;
        if (windowLeads >= 4 && windowLeads > 2 * wallpaperLeads)
            leads = Layer.Window;
        return new($"移動中に観測 {moving} 回\n壁紙が先 {wallpaperLeads} 回 / 窓が先 {windowLeads} 回\n" +
            $"最大ずれ {maximum} px（{maximum / (double)StepPixels:F1} 描画ステップ相当）\n" +
            $"表示時間の中央値  壁紙 {Median(wallLatency):F1} ms / 窓 {Median(windowLatency):F1} ms", leads);
    }

    private void RecordLatency(int offset, long time, HashSet<int> seen, List<double> samples)
    {
        int step = offset / StepPixels;
        if (step <= 0 || step > Steps || offset % StepPixels != 0)
            return;
        long start = Volatile.Read(ref inputTicks[step]);
        if (start != 0 && start <= time && seen.Add(step))
            samples.Add(Stopwatch.GetElapsedTime(start, time).TotalMilliseconds);
    }

    private static int FindMarker(Bitmap image, int y, Color expected)
    {
        for (int x = 0; x + 2 < image.Width; x++)
        {
            if (image.GetPixel(x, y).ToArgb() == expected.ToArgb() &&
                image.GetPixel(x + 2, y).ToArgb() == expected.ToArgb())
                return x - 4;
        }
        return -1;
    }

    private static double Median(List<double> samples)
    {
        samples.Sort();
        int middle = samples.Count / 2;
        return samples.Count % 2 == 0 ? (samples[middle - 1] + samples[middle]) / 2 : samples[middle];
    }

    public void Dispose()
    {
        Native.DwmUnregisterThumbnail(thumbnail);
        source.Dispose();
    }

    private sealed class MarkerWindow : Form
    {
        internal MarkerWindow()
        {
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
        }

        protected override bool ShowWithoutActivation => true;
    }
}
