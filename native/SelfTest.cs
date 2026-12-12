using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace DesktopCanvas;

internal static class SelfTest
{
    internal static int Run()
    {
        try
        {
            Rectangle original = new(100, 80, 640, 480);
            Viewport half = Viewport.Home.Zoom(new Point(100, 80), .5f);
            Rectangle projected = half.Project(original);
            Require(projected == new Rectangle(100, 80, 320, 240), "zoom anchor and dimensions");
            Require(half.Pan(-60, -30).Project(original).Location == new Point(40, 50), "world translation");
            Require(Viewport.MapPoint(new Point(260, 200), projected, original) == new Point(420, 320),
                "inverse pointer mapping");
            Require(Viewport.MapCrop(new Rectangle(120, 100, 300, 220), projected, original.Size) ==
                new Rectangle(40, 40, 600, 440), "clipped source rectangle");
            Require(Viewport.Home.Zoom(Point.Empty, .01f).Scale == .25f, "zoom clamp");
            Console.WriteLine("PASS: zoom, pan, pointer mapping and thumbnail clipping.");
            TestBackdrop();
            TestSpaceBackdrop();
            TestChromeZoomFeed().GetAwaiter().GetResult();
            TestOnPrivateDesktop(() =>
            {
                TestLayout();
                TestNative();
                TestRealWindowCanvas();
                TestProceduralWallpaper();
                TestWebWallpaperFallback();
                TestWallpaperAnimation();
                TestPanReplay();
                TestAddWindows();
                TestMaximizedCaptionButtons();
                TestExplorerCaptionButtons();
                TestFixedWindowSize();
                CompareZoomModes();
                TestMiniMapNavigation();
                TestHomeForegroundModes();
                TestImmersiveMode();
            });
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static async Task TestChromeZoomFeed()
    {
        string name = $"DesktopCanvas.ZoomTest.{Guid.NewGuid():N}";
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        using NamedPipeClientStream client = new(".", name, PipeDirection.In, PipeOptions.CurrentUserOnly);
        using StreamReader reader = new(client);
        using (ChromeZoomFeed feed = new(1.25f, name))
        {
            using (NamedPipeClientStream first = new(".", name, PipeDirection.In, PipeOptions.CurrentUserOnly))
            {
                await first.ConnectAsync(timeout.Token);
                using StreamReader firstReader = new(first);
                Require(await firstReader.ReadLineAsync(timeout.Token) == "1.25", "Chrome feed sends the current scale");
            }
            feed.Publish(.5f);
            await client.ConnectAsync(timeout.Token);
            Require(await reader.ReadLineAsync(timeout.Token) == "0.5", "Chrome feed reconnects with the latest scale");
            feed.Publish(1);
            feed.Publish(2);
            string? received;
            do
            {
                received = await reader.ReadLineAsync(timeout.Token);
            }
            while (received is not null && received != "2");
            Require(received == "2", "the feed sends the last published scale");
        }
        string? tail;
        do
        {
            tail = await reader.ReadLineAsync(timeout.Token);
            Require(tail is null or "2", "the feed does not send a stale scale at shutdown");
        }
        while (tail is not null);
        Console.WriteLine("PASS: Chrome zoom feed sends current scale, reconnects and closes with DCA.");
    }

    private static void TestLayout()
    {
        Size screen = new(1000, 600);
        Rectangle farWindow = new(2000, -60, 300, 200);
        Rectangle world = CanvasLayout.WorldBounds(screen, [farWindow]);
        Require(world == Rectangle.FromLTRB(-1500, -900, 2800, 1500),
            "layout bounds accommodate the widest view and include padding beyond distant windows");
        Viewport map = CanvasLayout.Fit(world, new Rectangle(0, 0, 200, 120));
        PointF target = map.Unproject(map.Project(farWindow).Location);
        Viewport jumped = CanvasLayout.CenterOn(target, screen, .75f);
        PointF centered = jumped.Unproject(new PointF(500, 300));
        Require(MathF.Abs(centered.X - target.X) < .01f && MathF.Abs(centered.Y - target.Y) < .01f
            && jumped.Scale == .75f, "minimap jump keeps zoom");
        Rectangle focused = CanvasLayout.Fit(farWindow, new Rectangle(Point.Empty, screen)).Project(farWindow);
        Require(focused == new Rectangle(50, 0, 900, 600), "focused window fits the whole workspace proportionally");
        using MiniMap minimap = new(new Rectangle(Point.Empty, screen), _ => { });
        minimap.Present(world, [farWindow], Viewport.Home, screen);
        RectangleF mapBounds = minimap.MapBounds;
        RectangleF homeFrame = minimap.ViewportBounds;
        foreach (float scale in new[] { .25f, .5f, 1f, 2f })
        {
            foreach (Point corner in new[] { new Point(world.Left, world.Top), new Point(world.Right, world.Bottom) })
            {
                Viewport edge = CanvasLayout.KeepVisibleIn(CanvasLayout.CenterOn(corner, screen, scale), screen, world);
                minimap.Present(world, [farWindow], edge, screen);
                RectangleF yellow = minimap.ViewportBounds;
                Require(minimap.MapBounds == mapBounds &&
                    Near(yellow.Width, homeFrame.Width / scale) && Near(yellow.Height, homeFrame.Height / scale),
                    "map scale is fixed and frame scales inversely with zoom");
                if (corner.X == world.Left)
                    Require(Near(yellow.Left, mapBounds.Left) && Near(yellow.Top, mapBounds.Top),
                        "frame touches the top-left canvas edge");
                else
                    Require(Near(yellow.Right, mapBounds.Right) && Near(yellow.Bottom, mapBounds.Bottom),
                        "frame touches the bottom-right canvas edge");
            }
        }
        foreach (int width in new[] { 1080, 1920, 2560 })
            foreach (int offset in new[] { 0, 1, width / 2, width - 1 })
                Require(Native.NormalizePointer(offset, width) * width / 65536 == offset,
                    "native pointer normalization hits the requested pixel");
        Console.WriteLine("PASS: minimap projection, jump, travel limit and focus geometry.");
    }

    private static bool Near(float first, float second) => MathF.Abs(first - second) < .001f;

    private static void TestBackdrop()
    {
        using Bitmap image = new(100, 80);
        using (Graphics graphics = Graphics.FromImage(image))
        {
            graphics.Clear(Color.Black);
            graphics.FillRectangle(Brushes.Red, 24, 32, 12, 12);
        }
        using CanvasBackdrop wallpaper = new(image, image.Size);
        using Bitmap canvas = new(100, 80);
        using Graphics output = Graphics.FromImage(canvas);
        Rectangle window = new(24, 32, 12, 12);

        Viewport home = Viewport.Home;
        Viewport moved = home.Zoom(new Point(12, 20), .5f).Pan(9, 7);
        Rectangle repeated = window;
        repeated.Offset(-image.Width, -image.Height);
        foreach ((Viewport view, Rectangle landmark) in new[]
        {
            (home, window), (moved, window),
            (home.Pan(image.Width, image.Height), repeated), (home, window),
        })
        {
            Rectangle projected = view.Project(landmark);
            wallpaper.Draw(output, view, new Rectangle(Point.Empty, canvas.Size));
            Point center = new(projected.X + projected.Width / 2, projected.Y + projected.Height / 2);
            Require(canvas.GetPixel(center.X, center.Y).ToArgb() == Color.Red.ToArgb(),
                "wallpaper landmark aligns with the projected window");
        }
        Console.WriteLine("PASS: wallpaper pixels and window geometry use the same camera.");
    }

    private static void TestSpaceBackdrop()
    {
        Size size = new(192, 108);
        Rectangle bounds = new(Point.Empty, size);
        using Bitmap first = new(size.Width, size.Height);
        using Bitmap second = new(size.Width, size.Height);
        foreach (WallpaperMode mode in new[] { WallpaperMode.SpaceStatic, WallpaperMode.SpaceTwinkle, WallpaperMode.SpaceDrift })
        {
            using CanvasBackdrop wallpaper = CanvasBackdrop.Load(size, mode)!;
            using (Graphics graphics = Graphics.FromImage(first))
                wallpaper.Draw(graphics, Viewport.Home, bounds);
            using (Graphics graphics = Graphics.FromImage(second))
                wallpaper.Draw(graphics, Viewport.Home.Pan(19, -13), bounds);
            for (int y = 15; y < size.Height - 2; y++)
            for (int x = 2; x < size.Width - 21; x++)
                Require(first.GetPixel(x, y) == second.GetPixel(x + 19, y - 13),
                    "space wallpaper pans with its stars");

            using (Graphics graphics = Graphics.FromImage(second))
                wallpaper.Draw(graphics, Viewport.Home.Pan(size.Width, -size.Height), bounds, seconds: 7);
            bool changed = false;
            for (int y = 2; y < size.Height - 2 && !changed; y++)
            for (int x = 2; x < size.Width - 2 && !changed; x++)
                changed = first.GetPixel(x, y) != second.GetPixel(x, y);
            Require(changed == wallpaper.IsAnimated, "only animated stars change over time");
        }
        Console.WriteLine("PASS: space wallpaper follows the camera, tiles periodically, and animates only when requested.");
    }

    private static void TestWallpaperAnimation()
    {
        Rectangle area = new(0, 0, 800, 600);
        using Form window = new() { StartPosition = FormStartPosition.Manual, Bounds = new(35, 55, 420, 310) };
        window.Show();
        Native.Candidate target = new(window.Handle, (uint)Environment.ProcessId, "AoD", "test");
        foreach (WallpaperMode mode in new[] { WallpaperMode.SpaceStatic, WallpaperMode.SpaceTwinkle, WallpaperMode.SpaceDrift })
        {
            using RealWindowCanvas canvas = new(area, [target], new(Wallpaper: mode));
            canvas.Show();
            if (mode == WallpaperMode.SpaceStatic)
            {
                PumpFor(180);
                Require(canvas.WallpaperFrameSeconds == 0, "static wallpaper has no animation clock");
            }
            else
            {
                PumpMessagesUntil(() => canvas.WallpaperFrameSeconds > 0, "wallpaper animates while visible");
                window.WindowState = FormWindowState.Maximized;
                canvas.DescribeDimensions();
                double pausedAt = canvas.WallpaperFrameSeconds;
                PumpFor(180);
                Require(canvas.WallpaperFrameSeconds == pausedAt, "maximizing an AoD pauses wallpaper animation");
                window.WindowState = FormWindowState.Normal;
                PumpMessagesUntil(() => canvas.WallpaperFrameSeconds > pausedAt,
                    "restoring the AoD resumes wallpaper animation");
            }
            canvas.Close();
        }
        Console.WriteLine("PASS: static space wallpaper stays still and both animations pause during maximization.");
    }

    private static void TestProceduralWallpaper()
    {
        WallpaperMode? defaultMode = Program.ParseWallpaper([]);
        Require(defaultMode == WallpaperMode.SpaceProcedural && new RealWindowCanvas.Options().Wallpaper == defaultMode,
            "normal startup selects the procedural wallpaper");
        Require(Program.ParseWallpaper(["--wallpaper=system"]) == WallpaperMode.System,
            "the tiled Windows wallpaper is still available on request");
        Require(Program.ParseWallpaper(["--wallpaper=space-procedural"]) == defaultMode,
            "explicitly selecting the procedural wallpaper matches normal startup");
        Size size = new(800, 560);
        Rectangle bounds = new(Point.Empty, size);
        using Form window = new() { StartPosition = FormStartPosition.Manual, Bounds = new(35, 55, 420, 310) };
        window.Show();
        Native.Candidate target = new(window.Handle, (uint)Environment.ProcessId, "AoD", "test");
        using RealWindowCanvas canvas = new(bounds, [target], new(Wallpaper: defaultMode!.Value));
        bool preparedDetail = false;
        canvas.WallpaperPainted += () => preparedDetail |= canvas.WallpaperDetailPending;
        canvas.Show();
        canvas.Refresh();
        Require(preparedDetail, "the default workspace paints procedural wallpaper and prepares detail");
        PumpMessagesUntil(() => !canvas.WallpaperDetailPending, "the default wallpaper finishes visible detail");
        using CanvasBackdrop wallpaper = CanvasBackdrop.Load(size, WallpaperMode.SpaceProcedural)!;
        using Bitmap origin = new(size.Width, size.Height);
        using Bitmap moved = new(size.Width, size.Height);
        void Render(Bitmap output, Viewport view)
        {
            wallpaper.Prepare(view, size, () => { });
            PumpMessagesUntil(() => !wallpaper.HasPendingDetail, "procedural wallpaper finishes visible detail");
            using Graphics graphics = Graphics.FromImage(output);
            wallpaper.Draw(graphics, view, bounds);
        }
        Viewport negative = Viewport.Home.Pan(61, 47);
        Render(origin, negative);
        Render(moved, negative.Pan(-29, -13));
        for (int y = 36; y < 500; y += 23)
        for (int x = 40; x < 740; x += 29)
            Require(origin.GetPixel(x, y) == moved.GetPixel(x - 29, y - 13),
                "the same world point keeps its color when panning across the origin");
        Render(moved, negative.Pan(-768, 0));
        Require(Enumerable.Range(0, 16).Count(i => origin.GetPixel(300 + i, 260) != moved.GetPixel(300 + i, 260)) > 8,
            "successive wallpaper chunks contain different scenery");
        Render(moved, negative.Zoom(Point.Empty, .25f));
        Render(moved, negative);
        Require(origin.GetPixel(360, 282) == moved.GetPixel(360, 282),
            "returning from 25 percent restores the same wallpaper");
        for (int y = 120; y < 400; y += 27)
        {
            Color left = moved.GetPixel(60, y);
            Color right = moved.GetPixel(61, y);
            Require(Math.Abs(left.B - right.B) <= 4, "the cloud color stays continuous across the chunk edge");
        }
        canvas.Close();
        Console.WriteLine("PASS: default procedural wallpaper preserves world positions and does not repeat chunks; system override is available.");
    }

    private static void TestWebWallpaperFallback()
    {
        Require(Program.ParseWallpaper(["--wallpaper=web-demo"]) == WallpaperMode.WebDemo,
            "the documented web wallpaper argument selects the local demo");
        string profileFile = Path.GetTempFileName();
        try
        {
            using Form window = new() { StartPosition = FormStartPosition.Manual, Bounds = new(35, 55, 420, 310) };
            window.Show();
            Native.Candidate target = new(window.Handle, (uint)Environment.ProcessId, "AoD", "test");
            using RealWindowCanvas canvas = new(new Rectangle(0, 0, 800, 600), [target],
                new(Wallpaper: WallpaperMode.WebDemo), webWallpaperProfile: profileFile);
            canvas.Show();
            PumpMessagesUntil(() => canvas.WebWallpaper?.Failure is not null,
                "an unusable WebView profile reports a fallback", seconds: 5);
            Require(canvas.WebWallpaper?.IsVisible == false && canvas.Visible &&
                canvas.MoveCanvas(Viewport.Home.Pan(20, 0), paintPanImmediately: true),
                "the procedural fallback leaves the canvas and panning available");
            canvas.Close();
        }
        finally { File.Delete(profileFile); }
        Console.WriteLine("PASS: an unavailable web wallpaper environment falls back to the procedural wallpaper.");
    }

    internal static int RunWallpaperBenchmark(bool webWallpaperOnly = false)
    {
        try
        {
            TestOnPrivateDesktop(() => MeasureWallpapers(webWallpaperOnly));
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static void MeasureWallpapers(bool webWallpaperOnly)
    {
        Rectangle area = new(0, 0, 1360, 840);
        using Process process = Process.GetCurrentProcess();
        WallpaperMode[] modes = webWallpaperOnly ? [WallpaperMode.WebDemo] :
            Enum.GetValues<WallpaperMode>().Where(mode => mode != WallpaperMode.WebDemo).ToArray();
        Console.WriteLine("1360x840 at 100%, four WinForms AoDs, 120 steps of 27 px per mode and pass.");
        Console.WriteLine("Pass,Wallpaper,Idle CPU ms/s,Median move-to-DCA-draw ms,P95 move-to-DCA-draw ms");
        int passes = webWallpaperOnly ? 1 : 2;
        for (int pass = 1; pass <= passes; pass++)
        {
            foreach (WallpaperMode mode in modes)
            {
                long lastMove = 0;
                using BenchmarkWindow first = new(new(95, 65, 450, 320), MarkMove);
                using BenchmarkWindow second = new(new(620, 65, 450, 320), MarkMove);
                using BenchmarkWindow third = new(new(95, 465, 450, 320), MarkMove);
                using BenchmarkWindow fourth = new(new(620, 465, 450, 320), MarkMove);
                void MarkMove() => lastMove = Stopwatch.GetTimestamp();
                BenchmarkWindow[] fixtures = [first, second, third, fourth];
                foreach (BenchmarkWindow fixture in fixtures)
                    fixture.Show();
                var targets = fixtures.Select(fixture => new Native.Candidate(fixture.Handle,
                    (uint)Environment.ProcessId, "Wallpaper benchmark fixture", "test")).ToArray();
                CanvasBackdrop? backdrop = CanvasBackdrop.Load(area.Size, mode);
                if (mode == WallpaperMode.System && backdrop is null)
                    Console.WriteLine("System wallpaper unavailable; the workspace uses the desktop color.");
                string? profile = webWallpaperOnly
                    ? Path.Combine(Path.GetTempPath(), $"DCA-WebWallpaper-Probe-{Guid.NewGuid():N}") : null;
                using RealWindowCanvas canvas = new(area, targets, new(Wallpaper: mode), backdrop: backdrop,
                    webWallpaperProfile: profile, webWallpaperOffline: webWallpaperOnly);
                Require(canvas.WindowCount == fixtures.Length, "the four benchmark windows are registered");
                long lastPaint = 0;
                canvas.WallpaperPainted += () => lastPaint = Stopwatch.GetTimestamp();
                canvas.Show();
                if (canvas.WebWallpaper is { } artwork)
                {
                    Application.DoEvents();
                    PumpMessagesUntil(() => artwork.IsReady || artwork.Failure is not null,
                        "the local web wallpaper starts offline or reports its fallback", seconds: 50);
                    if (!artwork.IsReady)
                        throw new InvalidOperationException($"Web wallpaper fallback: {artwork.Failure}");
                    Require(!ReadBrowserValue(artwork, "navigator.onLine").GetBoolean(),
                        "the compose probe runs with Chromium networking offline");
                    Require(ReadBrowserValue(artwork, "window.dcaWallpaperFrames").GetInt32() >= 2,
                        "the original Canvas 2D wallpaper draws multiple frames offline");
                    string? documentProtocol = ReadBrowserValue(artwork, "location.protocol").GetString();
                    ReadBrowserValue(artwork, "setTimeout(() => { location.href = 'https://example.invalid/'; }, 0); null");
                    PumpFor(200);
                    Require(ReadBrowserValue(artwork, "location.protocol").GetString() == documentProtocol,
                        "the web wallpaper blocks navigation away from its local document");
                    Require(Native.OwnsPoint(canvas.Handle, new Point(50, 40)),
                        "the wallpaper does not replace the canvas hit target");
                    Require(Native.OwnsPoint(first.Handle, first.PointToScreen(new Point(40, 40))),
                        "the foreground AoD retains its hit target");
                    Point background = new(50, 40);
                    SendMouse(canvas.Handle, 0x0201, 1, background);
                    SendMouse(canvas.Handle, 0x0200, 1, new Point(72, 40));
                    SendMouse(canvas.Handle, 0x0202, 0, new Point(72, 40));
                    PumpMessagesUntil(() => canvas.CurrentView.X == 22, "background drag pans over the web artwork");
                    SendMouse(canvas.Handle, 0x020A, (nuint)120 << 16, background);
                    PumpMessagesUntil(() => canvas.CurrentView.Scale > 1, "background wheel zooms over the web artwork");
                    Require(canvas.MoveCanvas(Viewport.Home), "restore the probe viewport before measuring");
                    first.WindowState = FormWindowState.Maximized;
                    PumpMessagesUntil(() => !artwork.IsVisible && artwork.IsSuspended,
                        "maximizing an AoD hides and suspends the web wallpaper");
                    first.WindowState = FormWindowState.Normal;
                    PumpMessagesUntil(() => artwork.IsVisible && !artwork.IsSuspended,
                        "restoring an AoD resumes the web wallpaper");
                    int resumedAt = ReadBrowserValue(artwork, "window.dcaWallpaperFrames").GetInt32();
                    PumpFor(250);
                    Require(ReadBrowserValue(artwork, "window.dcaWallpaperFrames").GetInt32() > resumedAt,
                        "Canvas 2D frames continue after an AoD restores");
                    Console.WriteLine("PASS: offline Canvas 2D frames, AoD hit target, pan, zoom, suspension and resumption.");
                }
                canvas.Update();
                PumpMessagesUntil(() => !canvas.WallpaperDetailPending, "wallpaper cache settles before the measurement");

                TimeSpan beforeCpu = process.TotalProcessorTime;
                Dictionary<int, TimeSpan> browserBefore = BrowserCpu(canvas.WebWallpaper);
                long start = Stopwatch.GetTimestamp();
                PumpFor(3000);
                double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
                double cpu = (process.TotalProcessorTime - beforeCpu).TotalMilliseconds /
                    seconds;
                if (canvas.WebWallpaper is not null)
                {
                    Dictionary<int, TimeSpan> browserAfter = BrowserCpu(canvas.WebWallpaper);
                    Require(browserAfter.Count > 0 && browserAfter.Keys.ToHashSet().SetEquals(browserBefore.Keys),
                        "the WebView2 process list stays stable during the sample");
                    cpu += browserAfter.Sum(entry => (entry.Value - browserBefore[entry.Key]).TotalMilliseconds) / seconds;
                }
                double[] samples = new double[120];
                for (int i = 0; i < samples.Length; i++)
                {
                    lastMove = lastPaint = 0;
                    Viewport next = Viewport.Home.Pan(i % 2 == 0 ? -27 : 0, 0);
                    Require(canvas.MoveCanvas(next, paintPanImmediately: true), "benchmark pan moves the viewport");
                    if (lastPaint == 0)
                        canvas.Update();
                    Require(lastMove != 0 && lastPaint >= lastMove, "benchmark windows move before the wallpaper is drawn");
                    samples[i] = Stopwatch.GetElapsedTime(lastMove, lastPaint).TotalMilliseconds;
                    PumpFor(8);
                }
                Array.Sort(samples);
                Console.WriteLine(FormattableString.Invariant(
                    $"{pass},{mode},{cpu:F1},{(samples[59] + samples[60]) / 2:F2},{samples[113]:F2}"));
                canvas.Close();
            }
            Array.Reverse(modes);
        }
    }

    private static System.Text.Json.JsonElement ReadBrowserValue(WebWallpaperBackdrop wallpaper, string script)
    {
        Task<string> result = wallpaper.EvaluateAsync(script);
        PumpMessagesUntil(() => result.IsCompleted, "the web wallpaper answers the probe");
        using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(result.GetAwaiter().GetResult());
        return document.RootElement.Clone();
    }

    private static Dictionary<int, TimeSpan> BrowserCpu(WebWallpaperBackdrop? artwork)
    {
        Dictionary<int, TimeSpan> result = [];
        foreach (int id in artwork?.ProcessIds.Distinct() ?? [])
        {
            using Process process = Process.GetProcessById(id);
            result.Add(id, process.TotalProcessorTime);
        }
        return result;
    }

    private sealed class BenchmarkWindow : Form
    {
        private readonly Action markMove;

        internal BenchmarkWindow(Rectangle bounds, Action markMove)
        {
            this.markMove = markMove;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            Bounds = bounds;
        }

        protected override void OnMove(EventArgs e)
        {
            base.OnMove(e);
            markMove?.Invoke();
        }
    }

    private static void PumpFor(int milliseconds)
    {
        long start = Stopwatch.GetTimestamp();
        do
        {
            Application.DoEvents();
            Thread.Sleep(4);
        }
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < milliseconds);
    }

    private static void TestOnPrivateDesktop(Action runTests)
    {
        nint desktop = CreateDesktopW($"DesktopCanvasTest-{Guid.NewGuid():N}", 0, 0, 0, 0x01FF, 0);
        if (desktop == 0)
            throw new System.ComponentModel.Win32Exception();
        Exception? failure = null;
        try
        {
            Thread thread = new(() =>
            {
                try
                {
                    if (!SetThreadDesktop(desktop))
                        throw new System.ComponentModel.Win32Exception();
                    ApplicationConfiguration.Initialize();
                    runTests();
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure is not null)
                throw new InvalidOperationException("Private desktop test failed.", failure);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    private static void TestNative()
    {
        using Form source = new() { Text = "Desktop Canvas self-test target", StartPosition = FormStartPosition.Manual,
            Location = new Point(40, 40), Size = new Size(400, 260), ShowInTaskbar = false };
        using Panel control = new() { Dock = DockStyle.Fill };
        source.Controls.Add(control);
        using Form destination = new() { StartPosition = FormStartPosition.Manual,
            Location = new Point(90, 120), Size = new Size(400, 260), ShowInTaskbar = false };
        source.Show();
        destination.Show();
        Application.DoEvents();

        int wheelDelta = 0;
        Point? down = null, up = null;
        control.MouseWheel += (_, args) => wheelDelta += args.Delta;
        control.MouseDown += (_, args) => down = args.Location;
        control.MouseUp += (_, args) => up = args.Location;
        Native.Candidate target = new(source.Handle, (uint)Environment.ProcessId, source.Text, "DesktopCanvas");
        Point local = new(40, 40);
        Point screen = control.PointToScreen(local);
        Require(Native.RouteMouse(target, screen, null) && down == local && up == local, "routed click delivery");
        Require(Native.RouteMouse(target, screen, -120) && wheelDelta == -120, "routed wheel delivery");
        Require(Native.TryPlacement(source.Handle, out Native.Placement placement), "read test window placement");
        Require(Native.GetWindowRect(source.Handle, out Native.Rect original), "read original bounds");
        Require(Native.SetWindowPos(source.Handle, 0, original.Left + 30, original.Top + 20, 0, 0,
            Native.PreserveZOrder | Native.PreserveSize | Native.NoActivate), "move test window");
        Require(Native.CanResize(source.Handle) &&
            Native.SetWindowPos(source.Handle, 0, 0, 0, original.Bounds.Width + 40, original.Bounds.Height + 25,
                Native.PreserveLocation | Native.PreserveZOrder | Native.NoActivate | Native.AsyncPosition) &&
            Native.GetWindowRect(source.Handle, out Native.Rect resized) &&
            resized.Bounds.Size == new Size(original.Bounds.Width + 40, original.Bounds.Height + 25),
            "resize native window without changing its location");
        Require(Native.SetWindowPlacement(source.Handle, placement) &&
            Native.GetWindowRect(source.Handle, out Native.Rect restored) && original.Bounds == restored.Bounds,
            "restore original bounds");
        Console.WriteLine("PASS: Win32 click/wheel delivery to a child HWND and exact placement restoration on a private desktop.");

        int result = Native.DwmRegisterThumbnail(destination.Handle, source.Handle, out nint thumbnail);
        if (result != 0)
        {
            Console.WriteLine($"SKIP: DWM composition unavailable on the private desktop (0x{result:X8}).");
            return;
        }
        try
        {
            Require(Native.DwmQueryThumbnailSourceSize(thumbnail, out Size size) == 0 &&
                size.Width > 0 && size.Height > 0, "DWM source size");
            Require(Native.UpdateThumbnail(thumbnail, new Rectangle(12, 12, 100, 70), new Rectangle(Point.Empty, size)),
                "apply scaled destination rectangle");
            Require(Native.UpdateThumbnail(thumbnail, Rectangle.Empty, Rectangle.Empty), "hide thumbnail");
            Console.WriteLine("PASS: registered, scaled and hid a DWM thumbnail on the private desktop.");
        }
        finally
        {
            Native.DwmUnregisterThumbnail(thumbnail);
        }

        Rectangle workArea = new(0, 0, 640, 480);
        using CompositionProbe probe = new(workArea, destination.Handle);
        using Bitmap image = new(workArea.Width, workArea.Height);
        using Graphics pixels = Graphics.FromImage(image);
        Viewport pan = Viewport.Home.Pan(CompositionProbe.StepPixels * 2, 0);
        Require(probe.Submit(pan), "submit diagnostic window marker");
        probe.Paint(pixels, pan);
        Point marker = new(workArea.Width / 4 + CompositionProbe.StepPixels * 2, workArea.Height / 3);
        int first = image.GetPixel(marker.X, marker.Y).ToArgb();
        probe.Reset(CompositionProbe.Layer.Wallpaper);
        probe.Paint(pixels, pan);
        Require(first != Color.Black.ToArgb() &&
            image.GetPixel(marker.X - CompositionProbe.StepPixels, marker.Y).ToArgb() == first,
            "diagnostic one-step delay applies to the selected layer");
        Console.WriteLine("PASS: live diagnostic window registration and optional marker delay.");
        TestCanvasResize(target, original.Bounds);
        TestThumbnailRecovery(target);
    }

    private static void TestCanvasResize(Native.Candidate target, Rectangle original)
    {
        using CanvasWindow canvas = new(new Rectangle(0, 0, 800, 600));
        Require(canvas.Start([target], false) is null, "start the canvas for a native target");
        canvas.Show();
        Application.DoEvents();
        Require(Native.TryFrame(target.Handle, out Rectangle frame), "read visible window bounds");
        Point middle = new(frame.X + frame.Width / 2, frame.Y + frame.Height / 2);
        Point? maximize = null;
        for (int y = frame.Top; y < frame.Top + 35 && maximize is null; y += 3)
            for (int x = frame.Right - 86; x < frame.Right - 20; x += 3)
                if (Native.HitRegion(target, new Point(x, y)) == Native.Region.Maximize)
                {
                    maximize = new Point(x, y);
                    break;
                }
        Require(maximize is not null, "find the fixture maximize button");
        Point caption = maximize.GetValueOrDefault();
        Viewport before = canvas.DisplayedView;
        SendMouse(canvas.Handle, 0x0201, 1, caption);
        SendMouse(canvas.Handle, 0x0202, 0, caption);
        Require(canvas.IsCanvasMaximized && canvas.Visible, "maximize in the canvas");
        CanvasRecovery recovery = canvas.OwnedForms.OfType<CanvasRecovery>().Single();
        recovery.Controls.OfType<Button>().Single().PerformClick();
        Require(!canvas.IsCanvasMaximized && canvas.Visible && canvas.DisplayedView == before,
            "restore the canvas with the dedicated button");
        SendMouse(canvas.Handle, 0x0201, 1, middle);
        SendMouse(canvas.Handle, 0x0202, 0, middle);
        Require(canvas.Visible && recovery.Controls.OfType<Label>().Single().Text.StartsWith("入力 /"),
            "unsupported input keeps the canvas visible and reports the input stage");

        Point grip = new(frame.Right - 4, frame.Bottom - 4);
        Point finish = new(grip.X + 36, grip.Y + 22);

        SendMouse(canvas.Handle, 0x0201, 1, grip);
        SendMouse(canvas.Handle, 0x0200, 1, finish);
        SendMouse(canvas.Handle, 0x0202, 0, finish);
        Require(Native.GetWindowRect(target.Handle, out Native.Rect changed) &&
            changed.Bounds.Location == original.Location &&
            changed.Bounds.Size == new Size(original.Width + 36, original.Height + 22),
            "canvas corner drag resizes the real window");

        canvas.Close();
        Require(Native.GetWindowRect(target.Handle, out Native.Rect restored) && restored.Bounds == original,
            "canvas close restores the resized window");
        Console.WriteLine("PASS: canvas corner gesture changes native size and restores it on exit.");
    }

    private static void TestThumbnailRecovery(Native.Candidate target)
    {
        List<nint> submissions = [];
        int failures = 0;
        using CanvasWindow canvas = new(new Rectangle(0, 0, 800, 600), (handle, destination, source) =>
        {
            submissions.Add(handle);
            if (failures == 0)
                return Native.UpdateThumbnail(handle, destination, source);
            failures--;
            return false;
        });
        Require(canvas.Start([target], false) is null, "start thumbnail recovery test");
        canvas.Show();
        nint original = submissions.Single();
        failures = 1;
        canvas.SetView(Viewport.Home.Pan(20, 20));
        Require(canvas.Render() && canvas.Visible && submissions.Count == 3 &&
            submissions[1] == original && submissions[2] != original, "failed thumbnail is replaced and retried once");

        failures = 2;
        canvas.SetView(Viewport.Home.Pan(40, 40));
        Require(canvas.Render() && canvas.Visible && submissions.Count == 5 &&
            submissions[3] == submissions[2] && submissions[4] != submissions[3],
            "a repeat failure does not close the canvas even when the only tile fails");
        CanvasRecovery recovery = canvas.OwnedForms.OfType<CanvasRecovery>().Single();
        Require(recovery.Controls.OfType<Label>().Single().Text.Contains("再登録後の表示更新"),
            "a repeat failure reports its drawing stage");
        Require(canvas.Render() && submissions.Count == 5, "failed tile is removed after one retry");
        canvas.Close();
        Console.WriteLine("PASS: live thumbnail retries once, reports a persistent failure and leaves DCA open.");
    }

    private static void TestRealWindowCanvas()
    {
        using RestackLimitedWindow first = new() { StartPosition = FormStartPosition.Manual, MinimumSize = new Size(220, 160),
            MaximumSize = new Size(470, 390), Bounds = new Rectangle(30, 50, 310, 220), ShowInTaskbar = false };
        using Form second = new() { StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(355, 90, 365, 260), ShowInTaskbar = false };
        first.Show();
        second.Show();
        Application.DoEvents();
        uint pid = (uint)Environment.ProcessId;
        Native.Candidate left = new(first.Handle, pid, "first", "test");
        Native.Candidate right = new(second.Handle, pid, "second", "test");
        Require(Native.GetWindowRect(left.Handle, out Native.Rect originalLeft), "read original first window");
        Require(Native.GetWindowRect(right.Handle, out Native.Rect originalRight), "read original second window");

        Rectangle workArea = new(0, 0, 800, 600);
        using Bitmap wallpaper = new(8, 8);
        using (Graphics graphics = Graphics.FromImage(wallpaper))
            graphics.Clear(Color.SteelBlue);
        using RealWindowCanvas canvas = new(workArea, [left, right],
            new RealWindowCanvas.Options(RespectWindowLimits: true),
            backdrop: new CanvasBackdrop(wallpaper, workArea.Size));
        Require(canvas.WindowCount == 2, "select two real windows without the thumbnail input allowlist");
        canvas.Show();
        Application.DoEvents();
        Point background = new(35, 450);
        PanChord input = canvas.PanChordInput!;
        Require(!input.Handle(0x0201, background) && !input.Handle(0x0202, background) &&
            !input.Handle(0x0201, background) && !input.Handle(0x0202, background),
            "background left clicks bypass the chord replay");
        Require(input.Handle(0x0204, background) && input.Handle(0x0201, background) &&
            input.Handle(0x0202, background) && input.Handle(0x0205, background),
            "right-first two-button pan remains available on the background");
        MiniMap map = canvas.OwnedForms.OfType<MiniMap>().Single();
        RectangleF beforePan = map.ViewportBounds;
        Viewport panned = Viewport.Home.Pan(75, 31);
        bool paintedBeforeMap = false;
        void ObservePanPaint(object? _, PaintEventArgs e)
        {
            if (canvas.CurrentView == panned && map.ViewportBounds == beforePan &&
                first.Bounds == panned.Project(originalLeft.Bounds) && second.Bounds == panned.Project(originalRight.Bounds))
                paintedBeforeMap = true;
        }
        canvas.Paint += ObservePanPaint;
        SendMouse(canvas.Handle, 0x0201, 1, background);
        SendMouse(canvas.Handle, 0x0202, 0, background);
        SendMouse(canvas.Handle, 0x0203, 1, background); // WM_LBUTTONDBLCLK
        SendMouse(canvas.Handle, 0x0200, 1, new Point(110, 481));
        SendMouse(canvas.Handle, 0x0202, 0, new Point(110, 481));
        Require(first.Bounds == originalLeft.Bounds && second.Bounds == originalRight.Bounds,
            "double-click drag input returns before applying window placement");
        PumpMessagesUntil(() => first.Left == originalLeft.Left + 75 && second.Left == originalRight.Left + 75,
            "released double-click drag reaches its final position");
        canvas.Paint -= ObservePanPaint;
        Require(paintedBeforeMap && map.ViewportBounds != beforePan,
            "the pan paints the wallpaper with the new view after moving both AoDs and before updating the minimap");
        Require(Native.GetWindowRect(left.Handle, out Native.Rect movedLeft) &&
            movedLeft.Bounds == Viewport.Home.Pan(75, 31).Project(originalLeft.Bounds) &&
            Native.GetWindowRect(right.Handle, out Native.Rect movedRight) &&
            movedRight.Bounds == Viewport.Home.Pan(75, 31).Project(originalRight.Bounds),
            "pan translates both HWND rectangles and keeps their sizes");
        Application.DoEvents();
        Require(IsAbove(left.Handle, canvas.Handle) && IsAbove(right.Handle, canvas.Handle),
            "both real windows stay above the DCA background after the move");
        Require(Native.OwnsPoint(left, new Point(movedLeft.Left + 50, movedLeft.Top + 70)),
            "the real window owns its visible content at the moved position");

        RectangleF fullFrame = map.ViewportBounds;
        RectangleF fullMap = map.MapBounds;
        RectangleF[] fullLayout = map.WindowBounds.ToArray();
        Point anchor = new(60, 450);
        Viewport half = panned.Zoom(anchor, .5f, .5f);
        Require(half.Unproject(anchor) == panned.Unproject(anchor), "wheel anchor remains at the same world point");
        SendMouse(canvas.Handle, 0x020A, unchecked((nuint)(ushort)-1200) << 16, anchor);
        PumpMessagesUntil(() => Near(map.ViewportBounds.Width, fullFrame.Width * 2),
            "background wheel reaches 50% and enlarges the yellow frame");
        Require(map.MapBounds == fullMap && Near(map.ViewportBounds.Height, fullFrame.Height * 2),
            "zoom changes the viewport frame while the minimap scale stays fixed");
        Rectangle expectedLeft = Rectangle.Round(half.Project((RectangleF)originalLeft.Bounds));
        Require(Native.GetWindowRect(left.Handle, out Native.Rect smallLeft) &&
            smallLeft.Bounds.Location == expectedLeft.Location && smallLeft.Bounds.Size == first.MinimumSize,
            $"zoom moves the first window and honors its minimum size ({smallLeft.Bounds})");
        Rectangle expectedRight = Rectangle.Round(half.Project((RectangleF)originalRight.Bounds));
        Require(Native.GetWindowRect(right.Handle, out Native.Rect smallRight) && smallRight.Bounds == expectedRight,
            $"zoom resizes the unconstrained window to {expectedRight}; measured {smallRight.Bounds}");
        RectangleF[] smallLayout = map.WindowBounds.ToArray();
        Require(map.ReferenceBounds.Single() == fullLayout[0] && smallLayout[1] == fullLayout[1] &&
            Near(smallLayout[0].Width, fullLayout[0].Width * (220f / expectedLeft.Width)),
            "the map separates the minimum-sized window from its reference");
        string smallReport = canvas.DescribeDimensions();
        Require(smallReport.Contains("表示倍率 50%") &&
            smallReport.Contains("基準 310 × 220 CRL ／ 要求 155 × 110 px ／ 実測 220 × 160 px"),
            "the text report distinguishes reference, requested size and measured size");
        Require(Native.OwnsPoint(left, new Point(smallLeft.Left + 30, smallLeft.Top + 70)),
            "Windows hit-tests the real window at the zoomed position");

        first.WindowState = FormWindowState.Maximized;
        Require(!canvas.MoveCanvas(Viewport.Home), "hold canvas position and zoom while an AoD is maximized");
        first.WindowState = FormWindowState.Normal;
        Require(Native.GetWindowRect(left.Handle, out Native.Rect restoredLeft) &&
            restoredLeft.Bounds == smallLeft.Bounds, "native restore returns to the zoomed rectangle");

        NotifyWinEvent(Native.MoveSizeStart, left.Handle, 0, 0);
        Application.DoEvents();
        Require(Native.SetWindowPos(left.Handle, 0, smallLeft.Left + 20, smallLeft.Top + 10, 0, 0,
            Native.PreserveSize | Native.PreserveZOrder | Native.NoActivate), "move minimum-sized test window");
        NotifyWinEvent(Native.MoveSizeEnd, left.Handle, 0, 0);
        Application.DoEvents();

        NotifyWinEvent(Native.MoveSizeStart, right.Handle, 0, 0);
        Application.DoEvents();
        int resizedWidth = smallRight.Bounds.Width + 24;
        int resizedHeight = smallRight.Bounds.Height + 15;
        Require(Native.SetWindowPos(right.Handle, 0, 0, 0, resizedWidth, resizedHeight,
            Native.PreserveLocation | Native.PreserveZOrder | Native.NoActivate), "resize the other window at 50%");
        NotifyWinEvent(Native.MoveSizeEnd, right.Handle, 0, 0);
        Application.DoEvents();
        Require(canvas.MoveCanvas(Viewport.Home), "return the zoom to 100%");
        Require(Native.GetWindowRect(left.Handle, out Native.Rect backAtHome) &&
            backAtHome.Bounds == Viewport.Home.Pan(40, 20).Project(originalLeft.Bounds),
            $"a move at 50% updates the baseline position and keeps its original size at 100% ({backAtHome.Bounds})");
        Require(Native.GetWindowRect(right.Handle, out Native.Rect resizedAtHome) &&
            resizedAtHome.Bounds.Size == new Size(resizedWidth * 2, resizedHeight * 2),
            "a manual resize at 50% sets the new base size");
        RectangleF[] editedLayout = map.WindowBounds.ToArray();
        Require(!map.ReferenceBounds.Any() && editedLayout[0].Location != fullLayout[0].Location &&
            Near(editedLayout[0].Width, fullLayout[0].Width) && editedLayout[1].Width > fullLayout[1].Width,
            "returning to 100% clears the reference outline and preserves manual edits");
        SendMouse(canvas.Handle, 0x020A, (nuint)1200 << 16, anchor);
        PumpMessagesUntil(() => Near(map.ViewportBounds.Width, fullFrame.Width / 2),
            "background wheel is capped at 200%");
        RectangleF[] largeLayout = map.WindowBounds.ToArray();
        Require(map.ReferenceBounds.Single() == editedLayout[0] && largeLayout[0].Width < editedLayout[0].Width &&
            largeLayout[1] == editedLayout[1] && !map.ViewportBounds.Contains(largeLayout[1]),
            "a maximum-sized window has an outline, and a window extending beyond the viewport does not");
        string limitsReport = canvas.DescribeDimensions();
        Require(limitsReport.Contains("上限を超える拡大 オフ") &&
            limitsReport.Contains("要求 620 × 440 px ／ 実測 470 × 390 px"),
            "disabling expansion preserves Windows limits and records the discrepancy");
        AnswerExitPrompt(map, DialogResult.Yes);
        Require(canvas.IsDisposed, "the minimap exit closes DCA");
        Require(Native.GetWindowRect(left.Handle, out Native.Rect endLeft) && endLeft.Bounds == originalLeft.Bounds &&
            Native.GetWindowRect(right.Handle, out Native.Rect endRight) && endRight.Bounds == originalRight.Bounds,
            "closing DCA restores both original placements");
        Console.WriteLine("PASS: real window zoom, min/max sizes, map outlines, dimensions report and restore.");
        TestAutomaticExpansion(first, second, left, right, originalLeft.Bounds, originalRight.Bounds);
    }

    private static void TestFixedWindowSize()
    {
        Rectangle left = new(110, 125, 175, 155);
        Rectangle right = new(530, 140, 180, 160);
        using Form editor = new() { StartPosition = FormStartPosition.Manual, Bounds = left, ShowInTaskbar = false };
        using Form controls = new() { StartPosition = FormStartPosition.Manual, Bounds = right, ShowInTaskbar = false };
        using TextBox text = new() { Multiline = true, Dock = DockStyle.Fill, Text = new string('W', 80) };
        using Button button = new() { Location = new Point(15, 15), Text = "Test" };
        editor.Controls.Add(text);
        controls.Controls.Add(button);
        editor.Show();
        controls.Show();

        uint pid = (uint)Environment.ProcessId;
        Native.Candidate edit = new(editor.Handle, pid, "editor", "test");
        Native.Candidate panel = new(controls.Handle, pid, "controls", "test");
        Size client = text.ClientSize;
        Point lastCharacter = text.GetPositionFromCharIndex(text.TextLength - 1);
        uint dpi = Native.GetDpiForWindow(edit.Handle);
        using RealWindowCanvas canvas = new(new Rectangle(0, 0, 1000, 700), [edit, panel],
            new RealWindowCanvas.Options(KeepWindowSize: true));
        canvas.Show();
        Application.DoEvents();

        MiniMap map = canvas.OwnedForms.OfType<MiniMap>().Single();
        RectangleF mapBounds = map.MapBounds;
        Point anchor = new(100, 100);
        foreach (float scale in new[] { .5f, 2f })
        {
            Viewport camera = Viewport.Home.Zoom(anchor, scale, .5f);
            Require(canvas.MoveCanvas(camera), "move with fixed live window sizes");
            Application.DoEvents();
            Require(Native.GetWindowRect(edit.Handle, out Native.Rect a) &&
                a.Bounds == new Rectangle(camera.Project(left).Location, left.Size),
                $"move editor without resizing at {scale}");
            Require(Native.GetWindowRect(panel.Handle, out Native.Rect b) &&
                b.Bounds == new Rectangle(camera.Project(right).Location, right.Size),
                $"move controls without resizing at {scale}");
            Require(text.ClientSize == client && text.GetPositionFromCharIndex(text.TextLength - 1) == lastCharacter &&
                Native.GetDpiForWindow(edit.Handle) == dpi, "editor keeps its wrapping and DPI");
            Require(Native.OwnsPoint(edit, text.PointToScreen(new Point(12, 12))) &&
                Native.OwnsPoint(panel, button.PointToScreen(new Point(8, 8))),
                "both real HWNDs own the visible control coordinates");
            Require(map.MapBounds == mapBounds &&
                Near(map.WindowBounds.First().Width / map.ViewportBounds.Width, left.Width / 1000f),
                "minimap viewport and actual window agree on its screen coverage");
        }

        Viewport half = Viewport.Home.Zoom(anchor, .5f, .5f);
        Require(canvas.MoveCanvas(half), "return to half zoom");
        NotifyWinEvent(Native.MoveSizeStart, edit.Handle, 0, 0);
        Application.DoEvents();
        Size resized = new(240, 190);
        Require(Native.SetWindowPos(edit.Handle, 0, 0, 0, resized.Width, resized.Height,
            Native.PreserveLocation | Native.PreserveZOrder | Native.NoActivate), "manually resize in fixed-size mode");
        NotifyWinEvent(Native.MoveSizeEnd, edit.Handle, 0, 0);
        PumpMessagesUntil(() => canvas.DescribeDimensions().Contains("要求 240 × 190 px"),
            "manual resize becomes the new fixed size");
        Require(canvas.MoveCanvas(Viewport.Home) &&
            Native.GetWindowRect(edit.Handle, out Native.Rect back) && back.Bounds == new Rectangle(left.Location, resized),
            "returning to 100% keeps the manual size and original anchor");

        canvas.Close();
        Require(Native.GetWindowRect(edit.Handle, out Native.Rect restored) && restored.Bounds == left &&
            Native.GetWindowRect(panel.Handle, out Native.Rect restoredPanel) && restoredPanel.Bounds == right,
            "closing fixed-size mode restores both original placements");
        Console.WriteLine("PASS: fixed-size zoom preserves Win32 window sizes, text wrapping, hit tests and manual resize.");
    }

    private static void CompareZoomModes()
    {
        Rectangle original = new(50, 50, 600, 320);
        Rectangle workArea = new(0, 0, 1360, 800);
        using Form source = new() { StartPosition = FormStartPosition.Manual, Bounds = original,
            ShowInTaskbar = false, AutoScaleMode = AutoScaleMode.None };
        const int ParagraphLength = 32;
        using Font font = new("Segoe UI", 16, GraphicsUnit.Pixel);
        using TextBox text = new() { Multiline = true, Dock = DockStyle.Fill,
            Text = string.Join(Environment.NewLine, Enumerable.Repeat(new string('W', ParagraphLength), 48)),
            ScrollBars = ScrollBars.Vertical, Font = font };
        using Button button = new() { Dock = DockStyle.Bottom, Height = 34, Text = "Zoom test" };
        source.Controls.Add(text);
        source.Controls.Add(button);
        source.Show();
        Application.DoEvents();

        Native.Candidate target = new(source.Handle, (uint)Environment.ProcessId, "Zoom test", "test",
            ExperimentalInput: true);
        float[] scales = [1, .5f, 2, 1];
        int originalLines = text.GetLineFromCharIndex(ParagraphLength - 1) + 1;
        int originalButton = button.Height;
        int originalLineHeight = text.Font.Height;

        using (RealWindowCanvas canvas = new(workArea, [target]))
        {
            canvas.Show();
            Application.DoEvents();
            foreach (float scale in scales)
            {
                Viewport view = Viewport.Home.Zoom(original.Location, scale);
                Require(canvas.MoveCanvas(view) && source.Bounds == view.Project(original),
                    $"real window matches the requested bounds at {scale:P0}");
                int lines = text.GetLineFromCharIndex(ParagraphLength - 1) + 1;
                Require(button.Height == originalButton && text.Font.Height == originalLineHeight,
                    "resizing a real window leaves the fixture's UI and font sizes unchanged");
                Require(scale == .5f ? lines > originalLines : lines == originalLines,
                    "the first paragraph wraps onto more lines at 50% and returns at 100%");
                Require(Native.OwnsPoint(target, button.PointToScreen(new Point(14, 12))) &&
                    Native.OwnsPoint(target, text.PointToScreen(new Point(12, 12))),
                    "Windows hit-tests the real window at the actual UI coordinates");
                Console.WriteLine($"ZOOM real {scale:P0}: {source.Width}x{source.Height}, " +
                    $"paragraph lines={lines}, font line height={text.Font.Height}, button height={button.Height}");
                if (scale != 1)
                    CheckRealZoomInput(text, scale);
            }
            canvas.Close();
        }
        Require(source.Bounds == original, "closing the real canvas restores the source");

        Require(Native.TryFrame(source.Handle, out Rectangle frame), "read zoom fixture visible frame");
        Rectangle destination = Rectangle.Empty;
        Rectangle crop = Rectangle.Empty;
        using CanvasWindow thumbnails = new(workArea, (handle, dest, src) =>
        {
            destination = dest;
            crop = src;
            return Native.UpdateThumbnail(handle, dest, src);
        });
        Require(thumbnails.Start([target], true) is null, "start the thumbnail zoom comparison");
        thumbnails.Show();
        Application.DoEvents();
        Rectangle fullSource = crop;
        Require(!fullSource.IsEmpty, "DWM thumbnail rendered a source rectangle");
        foreach (float scale in scales)
        {
            Viewport view = Viewport.Home.Zoom(frame.Location, scale);
            thumbnails.SetView(view);
            Require(thumbnails.Render() && destination == view.Project(frame) && crop == fullSource,
                $"DWM scales the destination without cropping the source at {scale:P0}");
            Require(source.Bounds == original && text.GetLineFromCharIndex(ParagraphLength - 1) + 1 == originalLines &&
                button.Height == originalButton && text.Font.Height == originalLineHeight,
                "thumbnail zoom preserves the source window and its layout");
            Console.WriteLine($"ZOOM DWM {scale:P0}: destination={destination.Width}x{destination.Height}, " +
                $"source={crop.Width}x{crop.Height}, paragraph lines={originalLines}, " +
                $"projected font line height={originalLineHeight * scale:0.#}, button height={originalButton * scale:0.#}");
            if (scale != 1)
                CheckThumbnailZoomInput(thumbnails, text, destination, frame, scale);
        }
        thumbnails.Close();
        Require(source.Bounds == original, "closing the thumbnail canvas preserves the source bounds");
        Console.WriteLine("PASS: real and thumbnail zoom layout comparison on the same window.");
    }

    private static void CheckRealZoomInput(TextBox text, float scale)
    {
        string originalText = text.Text;
        text.Select(0, 0);
        text.ScrollToCaret();
        Point start = new(22, 12);
        Point finish = new(85, 12);
        SendMouse(text.Handle, 0x0201, 1, start);
        SendMouse(text.Handle, 0x0202, 0, start);
        Require(text.SelectionStart > 0, "clicking the real text control moves the caret");
        SendMouse(text.Handle, 0x0201, 1, start);
        SendMouse(text.Handle, 0x0200, 1, finish);
        SendMouse(text.Handle, 0x0202, 0, finish);
        Require(text.SelectionLength > 0, "dragging on the real text control selects text");
        SendMessageW(text.Handle, 0x0102, 'あ', 1); // WM_CHAR, not an IME composition.
        Require(text.Text.Contains('あ'), "the real text control accepts a committed Unicode character");
        text.Text = originalText;
        text.Select(0, 0);
        text.ScrollToCaret();
        nint before = FirstVisibleLine(text);
        SendMouse(text.Handle, 0x020A, unchecked((nuint)(ushort)-120) << 16, text.PointToScreen(start));
        Require(FirstVisibleLine(text) > before, "wheel scrolls the real text control");
        Console.WriteLine($"INPUT real {scale:P0}: native hit-test, caret, selection, Unicode character and wheel passed");
    }

    private static void CheckThumbnailZoomInput(CanvasWindow canvas, TextBox text, Rectangle destination,
        Rectangle sourceFrame, float scale)
    {
        text.Select(0, 0);
        text.ScrollToCaret();
        Point start = Viewport.MapPoint(text.PointToScreen(new Point(22, 12)), sourceFrame, destination);
        Point finish = Viewport.MapPoint(text.PointToScreen(new Point(85, 12)), sourceFrame, destination);
        nint before = FirstVisibleLine(text);
        SendMouse(canvas.Handle, 0x020A, unchecked((nuint)(ushort)-120) << 16, start);
        Require(FirstVisibleLine(text) > before,
            "thumbnail wheel scrolls the text control at the scaled coordinates");

        SendMouse(canvas.Handle, 0x0201, 1, start);
        SendMouse(canvas.Handle, 0x0202, 0, start);
        CanvasRecovery recovery = canvas.OwnedForms.OfType<CanvasRecovery>().Single();
        string notice = recovery.Controls.OfType<Label>().Single().Text;
        Require(text.SelectionStart > 0 || notice.Contains("アクティブ化"),
            "a scaled click either reaches the text control or reports the private desktop activation failure");
        string click = text.SelectionStart > 0 ? "caret moved" : "foreground activation refused";
        SendMouse(canvas.Handle, 0x0201, 1, start);
        SendMouse(canvas.Handle, 0x0200, 1, finish);
        SendMouse(canvas.Handle, 0x0202, 0, finish);
        Require(text.SelectionLength == 0 && recovery.Controls.OfType<Label>().Single().Text.Contains("未対応"),
            "the non-browser thumbnail path reports that drag selection is unsupported");
        Console.WriteLine($"INPUT DWM {scale:P0}: wheel scrolled, click={click}, drag selection unsupported");
    }

    private static nint FirstVisibleLine(TextBox text) => SendMessageW(text.Handle, 0x00CE, 0, 0);

    private static void TestMiniMapNavigation()
    {
        Rectangle original = new(70, 60, 360, 250);
        Rectangle workArea = new(0, 0, 800, 600);
        string homePath = Path.Combine(Path.GetTempPath(), $"dca-home-{Guid.NewGuid():N}.json");
        using Form window = new() { StartPosition = FormStartPosition.Manual, Bounds = original, ShowInTaskbar = false };
        window.Show();
        Native.Candidate target = new(window.Handle, (uint)Environment.ProcessId, "Minimap test", "test");
        RectangleF savedFrame;
        try
        {
            using (RealWindowCanvas canvas = new(workArea, [target], homePath: homePath))
            {
                canvas.Show();
                Application.DoEvents();
                MiniMap map = canvas.OwnedForms.OfType<MiniMap>().Single();
                Button home = (Button)map.Controls["home"]!;
                RectangleF originalFrame = map.ViewportBounds;
                RectangleF mapBounds = map.MapBounds;
                Point center = Point.Round(new PointF(originalFrame.X + originalFrame.Width / 2,
                    originalFrame.Y + originalFrame.Height / 2));
                Point click = new(center.X + 14, center.Y + 7);
                DragMap(map, click, click, MouseButtons.Left);
                Require(map.ViewportBounds.Size == originalFrame.Size && map.ViewportBounds.Location != originalFrame.Location,
                    "minimap click pans without zooming");
                home.PerformClick();
                Require(map.ViewportBounds == originalFrame, "unset home restores the starting view");

                Require(map.Controls["pan"] is null, "the minimap has no hand button");
                Point withinAod = new(original.Left + 40, original.Top + 65);
                Require(Native.OwnsPoint(target, withinAod), "the AoD owns its content before chord pan");
                TestPanChord(canvas, window, original, withinAod);

                Point first = new(center.X - 8, center.Y - 6);
                Point last = new(center.X + 8, center.Y + 6);
                DragMap(map, first, last);
                RectangleF selectionFrame = map.ViewportBounds;
                Require(Near(selectionFrame.Width, originalFrame.Width / 2), "a small right selection can zoom to 200 percent");
                home.PerformClick();
                DragMap(map, last, first);
                Require(map.ViewportBounds == selectionFrame, "a reverse drag selects the same range");
                home.PerformClick();
                DragMap(map, new Point(first.X, last.Y), new Point(last.X, first.Y));
                Require(map.ViewportBounds == selectionFrame, "an upward drag selects the same range");
                home.PerformClick();
                DragMap(map, new Point(last.X, first.Y), new Point(first.X, last.Y));
                Require(map.ViewportBounds == selectionFrame, "a downward-left drag selects the same range");

                SendMouse(map.Handle, 0x0204, 2, first);
                SendMouse(map.Handle, 0x0200, 2, last);
                map.Capture = false;
                SendMouse(map.Handle, 0x0205, 0, last);
                Require(map.ViewportBounds == selectionFrame, "capture loss cancels the range selection");

                SendMouse(map.Handle, 0x0204, 2, first);
                SendMouse(map.Handle, 0x0200, 2, click);
                Message escape = Message.Create(map.Handle, 0x0100, (nint)Keys.Escape, 0);
                Require(map.PreProcessMessage(ref escape), "Escape is handled during range selection");
                SendMouse(map.Handle, 0x0205, 0, click);
                Require(map.ViewportBounds == selectionFrame, "Escape cancels without changing the viewport");

                Point wideStart = new((int)MathF.Ceiling(mapBounds.Left + 2), (int)MathF.Ceiling(mapBounds.Top + 2));
                Point wideEnd = new((int)MathF.Floor(mapBounds.Right - 2), (int)MathF.Floor(mapBounds.Bottom - 2));
                DragMap(map, wideEnd, wideStart);
                RectangleF wideFrame = map.ViewportBounds;
                Require(wideFrame.Width > originalFrame.Width * 2 && wideFrame.Width <= originalFrame.Width * 4 &&
                    Near(wideFrame.Width / wideFrame.Height, (float)workArea.Width / workArea.Height) &&
                    wideFrame.Left <= wideStart.X && wideFrame.Right >= wideEnd.X &&
                    wideFrame.Top <= wideStart.Y && wideFrame.Bottom >= wideEnd.Y,
                    "the wide selection fits below 50 percent while preserving the viewport aspect ratio");
                SendMouse(map.Handle, 0x020A, unchecked((nuint)(ushort)-120) << 16, map.PointToScreen(center));
                Application.DoEvents();
                Require(map.ViewportBounds == wideFrame, "wheel down does not reduce a sub-50-percent view");
                SendMouse(map.Handle, 0x020A, (nuint)120 << 16, map.PointToScreen(center));
                PumpMessagesUntil(() => Near(map.ViewportBounds.Width, originalFrame.Width * 2),
                    "wheel up returns a sub-50-percent view to 50 percent");
                SendMouse(map.Handle, 0x020A, (nuint)120 << 16, map.PointToScreen(center));
                PumpMessagesUntil(() => map.ViewportBounds.Width < originalFrame.Width * 2, "minimap wheel zooms in");
                Require(map.MapBounds == mapBounds, "minimap wheel preserves the scale of the map");
                SendMouse(map.Handle, 0x020A, (nuint)2400 << 16, map.PointToScreen(center));
                PumpMessagesUntil(() => Near(map.ViewportBounds.Width, originalFrame.Width / 2),
                    "minimap wheel reaches at most 200 percent");
                SendMouse(map.Handle, 0x020A, unchecked((nuint)(ushort)-2400) << 16, map.PointToScreen(center));
                PumpMessagesUntil(() => Near(map.ViewportBounds.Width, originalFrame.Width * 2),
                    "minimap wheel reaches at least 50 percent from the ordinary range");

                DragMap(map, click, click, MouseButtons.Left);
                savedFrame = map.ViewportBounds;
                map.HomeMenu!.Items[0].PerformClick();
                Require(HomePosition.Load(homePath) is not null, "save the viewport center and scale through the home menu");
                window.WindowState = FormWindowState.Maximized;
                canvas.DescribeDimensions();
                RectangleF maximizedFrame = map.ViewportBounds;
                DragMap(map, first, last);
                home.PerformClick();
                SendMouse(map.Handle, 0x020A, (nuint)120 << 16, map.PointToScreen(center));
                Application.DoEvents();
                Require(map.ViewportBounds == maximizedFrame, "map operations preserve a maximized window's view lock");
                window.WindowState = FormWindowState.Normal;
                canvas.DescribeDimensions();
                RectangleF beforeDecline = map.ViewportBounds;
                AnswerExitPrompt(map, DialogResult.No);
                Require(!canvas.IsDisposed && map.ViewportBounds == beforeDecline && window.Bounds != original,
                    "declining minimap exit leaves the canvas and its window placement in use");
                AnswerExitPrompt(map, DialogResult.Yes);
                Require(canvas.IsDisposed && window.Bounds == original, "minimap exit restores window placement");
            }
            using RealWindowCanvas reopened = new(workArea, [target], homePath: homePath);
            reopened.Show();
            Application.DoEvents();
            MiniMap reopenedMap = reopened.OwnedForms.OfType<MiniMap>().Single();
            ((Button)reopenedMap.Controls["home"]!).PerformClick();
            Require(Near(reopenedMap.ViewportBounds.X, savedFrame.X) && Near(reopenedMap.ViewportBounds.Y, savedFrame.Y) &&
                Near(reopenedMap.ViewportBounds.Width, savedFrame.Width), "home survives a new DCA session");
            using Form cover = new() { StartPosition = FormStartPosition.Manual, Bounds = workArea, ShowInTaskbar = false };
            cover.Show();
            Require(Native.SetWindowPos(window.Handle, cover.Handle, 0, 0, 0, 0,
                Native.PreserveLocation | Native.PreserveSize | Native.NoActivate) && IsAbove(cover.Handle, window.Handle),
                "a non-AoD window covers the AoD at home");
            ((Button)reopenedMap.Controls["home"]!).PerformClick();
            PumpMessagesUntil(() => IsAbove(window.Handle, cover.Handle),
                "home raises the AoD after returning, even when the saved viewport is unchanged");
            Require(Native.SetWindowPos(window.Handle, cover.Handle, 0, 0, 0, 0,
                Native.PreserveLocation | Native.PreserveSize | Native.NoActivate), "cover the AoD again");
            Control homeButton = reopenedMap.Controls["home"]!;
            ContextMenuStrip homeMenu = reopenedMap.HomeMenu!;
            SendMouse(homeButton.Handle, 0x0204, 2, new Point(8, 8));
            SendMouse(homeButton.Handle, 0x0205, 0, new Point(8, 8));
            PumpMessagesUntil(() => homeMenu.Visible && IsAbove(window.Handle, cover.Handle),
                "default home right click keeps the menu open and raises the AoD");
            string defaultTrace = reopened.DescribeHomeFront();
            Require(defaultTrace.Contains("方式 after-z", StringComparison.Ordinal) &&
                defaultTrace.IndexOf(" Opened ｜", StringComparison.Ordinal) <
                defaultTrace.IndexOf(" RaiseWindows 開始 ｜", StringComparison.Ordinal),
                "default home right click uses the menu-preserving after-z timing");
            homeMenu.Close();
            Require(Native.SetWindowPos(window.Handle, cover.Handle, 0, 0, 0, 0,
                Native.PreserveLocation | Native.PreserveSize | Native.NoActivate), "cover the AoD before pressing power");
            AnswerExitPrompt(reopenedMap, DialogResult.No, () => IsAbove(window.Handle, cover.Handle));
            PumpMessagesUntil(() => IsAbove(window.Handle, cover.Handle),
                "the AoD stays in front after canceling the exit prompt");
            reopened.Close();
            File.WriteAllText(homePath, "{invalid");
            Require(HomePosition.Load(homePath) is null, "invalid home settings fall back to the default");
            Console.WriteLine("PASS: minimap navigation, chord pan over an AoD, foreground actions and window restore.");
        }
        finally
        {
            File.Delete(homePath);
        }
    }

    private static void TestAddWindows()
    {
        using Form first = new() { StartPosition = FormStartPosition.Manual, Bounds = new(70, 90, 420, 280) };
        first.Show();
        uint pid = (uint)Environment.ProcessId;
        Native.Candidate startup = new(first.Handle, pid, "Startup fixture", "test");
        Rectangle startupOriginal = first.Bounds;
        using RealWindowCanvas canvas = new(new Rectangle(0, 0, 800, 600), [startup],
            new RealWindowCanvas.Options(RespectWindowLimits: true));
        canvas.Show();
        Application.DoEvents();
        MiniMap map = canvas.OwnedForms.OfType<MiniMap>().Single();
        Require(canvas.MoveCanvas(new Viewport(80, 60, .5f)) &&
            canvas.DescribeDimensions().Contains("表示倍率 50%"), "pan and zoom before adding an AoD");
        Viewport beforeAdd = new(first.Left - startupOriginal.Left * .5f, first.Top - startupOriginal.Top * .5f, .5f);
        Rectangle firstOnCanvas = first.Bounds;

        bool cancelled = false;
        using (System.Windows.Forms.Timer timer = new() { Interval = 25 })
        {
            timer.Tick += (_, _) =>
            {
                if (Application.OpenForms.OfType<Program.WindowPicker>().FirstOrDefault() is not { } picker)
                    return;
                timer.Stop();
                cancelled = picker.Owner == canvas && picker.CancelButton is not null;
                picker.DialogResult = DialogResult.Cancel;
            };
            timer.Start();
            ((Button)map.Controls["addWindows"]!).PerformClick();
        }
        Require(cancelled && canvas.WindowCount == 1 && first.Bounds == firstOnCanvas,
            "the minimap plus opens an owned picker and cancelling preserves the canvas");

        using Form second = new() { StartPosition = FormStartPosition.Manual, Bounds = new(360, 110, 260, 230) };
        using Form third = new() { StartPosition = FormStartPosition.Manual, Bounds = new(250, 350, 220, 160) };
        using Form gone = new();
        second.Show();
        third.Show();
        gone.Show();
        Native.Candidate added = new(second.Handle, pid, "Second fixture", "test");
        Native.Candidate more = new(third.Handle, pid, "Third fixture", "test");
        Native.Candidate closed = new(gone.Handle, pid, "Closed fixture", "test");
        gone.Close();
        Rectangle secondOriginal = second.Bounds;
        Rectangle thirdOriginal = third.Bounds;

        Require(canvas.AddWindows([added, startup, closed, more, added]).SequenceEqual(
            [startup.Title, closed.Title, added.Title]) && canvas.WindowCount == 3 &&
            map.WindowBounds.Count() == 3, "add both live windows, skip closed and duplicate windows");
        Require(first.Bounds == firstOnCanvas && second.Bounds == secondOriginal && third.Bounds == thirdOriginal &&
            canvas.DescribeDimensions().Contains("表示倍率 50%"),
            "adding windows preserves their rectangles and the current scale");

        PanChord hook = canvas.PanChordInput!;
        Point anchor = new(second.Left + 35, second.Top + 65);
        Point moved = new(anchor.X - 16, anchor.Y - 12);
        Require(hook.Handle(0x0204, anchor) && hook.Handle(0x0201, anchor),
            "the new AoD participates in two-button pan");
        hook.Handle(0x0200, moved);
        hook.Handle(0x0202, moved);
        hook.Handle(0x0205, moved);
        PumpMessagesUntil(() => second.Left == secondOriginal.Left - 16 && first.Left == firstOnCanvas.Left - 16 &&
            third.Left == thirdOriginal.Left - 16, "pan moves all registered windows");
        Viewport afterPan = beforeAdd.Pan(-16, -12);
        Require(canvas.MoveCanvas(afterPan.Zoom(Point.Empty, 1.25f)) &&
            first.Width == (int)MathF.Round(startupOriginal.Width * .625f) &&
            second.Width == (int)MathF.Round(secondOriginal.Width * 1.25f) &&
            third.Width == (int)MathF.Round(thirdOriginal.Width * 1.25f),
            $"zoom resizes all registered windows ({first.Bounds}, {second.Bounds}, {third.Bounds})");

        int resized = 0;
        second.SizeChanged += (_, _) => resized++;
        Point wheel = new(20, 500);
        SendMouse(canvas.Handle, 0x020A, (nuint)120 << 16, wheel);
        SendMouse(canvas.Handle, 0x020A, (nuint)120 << 16, wheel);
        int zoomedWidth = (int)MathF.Round(secondOriginal.Width * 1.25f * 1.1547f * 1.1547f);
        PumpMessagesUntil(() => second.Width == zoomedWidth, "both wheel steps reach the new AoD");
        Require(resized == 1, "rapid wheel steps resize the AoD together");
        canvas.Close();
        Require(first.Bounds == startupOriginal && second.Bounds == secondOriginal && third.Bounds == thirdOriginal,
            "closing the canvas restores each window's pre-registration placement");

        using RealWindowCanvas empty = new(new Rectangle(0, 0, 800, 600), [startup]);
        empty.Show();
        first.Close();
        empty.DescribeDimensions();
        Require(empty.WindowCount == 0 && empty.AddWindows([added]).Count == 0 && empty.WindowCount == 1,
            "a running canvas can add a window after its last AoD closes");
        empty.Close();
        Console.WriteLine("PASS: add AoDs at the current viewport, cancel, skip unavailable windows and restore placements.");
    }

    private static void TestMaximizedCaptionButtons()
    {
        using Form window = new() { StartPosition = FormStartPosition.Manual, Bounds = new(35, 55, 420, 310) };
        window.Show();
        Native.Candidate target = new(window.Handle, (uint)Environment.ProcessId, "AoD", "test");
        using RealWindowCanvas canvas = new(new Rectangle(0, 0, 800, 600), [target]);
        canvas.Show();
        Application.DoEvents();
        PanChord input = canvas.PanChordInput!;
        MiniMap map = canvas.OwnedForms.OfType<MiniMap>().Single();
        Require(map.Visible, "the minimap starts visible for a normal AoD");
        Rectangle original = window.Bounds;

        foreach (Native.Region button in new[] { Native.Region.Minimize, Native.Region.Maximize, Native.Region.Close })
        {
            Point normal = FindCaptionButton(target, button);
            Require(!canvas.HandleMaximizedCaptionButton(true, normal) &&
                !canvas.HandleMaximizedCaptionButton(false, normal), $"normal {button} remains native");
            SendMessageW(target.Handle, 0x0112, 0xF030, 0); // SC_MAXIMIZE
            Application.DoEvents();
            Require(Native.IsZoomed(target.Handle), "the native maximize command still works");
            PumpMessagesUntil(() => !Native.IsWindowVisible(map.Handle),
                "maximizing an AoD hides the minimap window");
            Point maximized = FindCaptionButton(target, button);
            if (button == Native.Region.Maximize)
            {
                Require(!input.Handle(0x0201, maximized) && !input.Handle(0x0202, maximized),
                    "the standard restore button remains native");
                SendMessageW(target.Handle, 0x0112, 0xF120, 0); // SC_RESTORE
            }
            else
            {
                Point other = FindCaptionButton(target, Native.Region.Maximize);
                Require(input.Handle(0x0201, maximized) && input.Handle(0x0202, other),
                    "a cancelled caption click consumes its press and release");
                Application.DoEvents();
                Require(Native.IsZoomed(target.Handle), "releasing off the original button does not restore");
                Require(input.Handle(0x0201, maximized) && input.Handle(0x0202, maximized),
                    $"maximized {button} is handled by the canvas input hook");
            }
            PumpMessagesUntil(() => window.WindowState == FormWindowState.Normal && window.Bounds == original &&
                Native.IsWindowVisible(map.Handle),
                $"{button} restores the original AoD rectangle and the minimap");
        }

        using Form outsider = new() { WindowState = FormWindowState.Maximized };
        outsider.Show();
        canvas.DescribeDimensions();
        Require(map.Visible, "a maximized unselected window does not hide the minimap");
        Native.Candidate unselected = new(outsider.Handle, target.ProcessId, "unselected", "test");
        Point unrelatedClose = FindCaptionButton(unselected, Native.Region.Close);
        Require(!input.Handle(0x0201, unrelatedClose) && !input.Handle(0x0202, unrelatedClose),
            "a maximized window outside the canvas retains caption input");
        SendMessageW(target.Handle, 0x0112, 0xF020, 0); // SC_MINIMIZE
        Require(Native.IsIconic(target.Handle), "a normal AoD can still minimize");
        SendMessageW(target.Handle, 0x0112, 0xF120, 0);
        SendMessageW(target.Handle, 0x0112, 0xF060, 0); // SC_CLOSE
        Require(window.IsDisposed, "a normal AoD can still close");
        Console.WriteLine("PASS: maximizing an AoD hides the minimap; all restore buttons bring it back with the original placement.");
    }

    private static Point FindCaptionButton(Native.Candidate target, Native.Region button)
    {
        Require(Native.TryFrame(target.Handle, out Rectangle frame), "read caption fixture bounds");
        for (int y = Math.Max(0, frame.Top); y < frame.Top + 55; y += 3)
            for (int x = frame.Right - 2; x > Math.Max(frame.Left, frame.Right - 240); x -= 4)
            {
                Point point = new(x, y);
                if (Native.HitRegion(target, point) == button && Native.OwnsPoint(target, point))
                    return point;
            }
        throw new InvalidOperationException($"could not locate the visible fixture {button} button");
    }

    private static void TestExplorerCaptionButtons()
    {
        using ExplorerCaptionFixture window = new() { StartPosition = FormStartPosition.Manual,
            Bounds = new(50, 70, 440, 310) };
        window.Show();
        Native.Candidate target = new(window.Handle, (uint)Environment.ProcessId, "Explorer caption fixture", "explorer");
        using RealWindowCanvas canvas = new(new Rectangle(0, 0, 800, 600), [target]);
        canvas.Show();
        Application.DoEvents();
        Rectangle original = window.Bounds;
        PanChord input = canvas.PanChordInput!;
        foreach (Native.Region button in new[] { Native.Region.Minimize, Native.Region.Close })
        {
            window.WindowState = FormWindowState.Maximized;
            Require(Native.TryFrame(target.Handle, out Rectangle frame), "read the maximized Explorer fixture");
            Rectangle closeArea = new(frame.Right - 40, Math.Max(0, frame.Top) + 6, 32, 20);
            Rectangle minimizeArea = new(frame.Right - 120, closeArea.Y, 32, 20);
            window.CloseArea = closeArea;
            window.MinimizeArea = minimizeArea;
            Point point = button == Native.Region.Close ? closeArea.Location : minimizeArea.Location;
            point.Offset(10, 8);
            Require(Native.HitRegion(target, point) == Native.Region.Client &&
                Native.CaptionButtonAt(target, point) == button, $"identify {button} from title bar info despite HTCLIENT");
            Require(input.Handle(0x0201, point) && input.Handle(0x0202, point),
                $"route Explorer-style {button} clicks to restore");
            PumpMessagesUntil(() => window.WindowState == FormWindowState.Normal && window.Bounds == original,
                $"Explorer-style {button} restores the AoD to its previous rectangle");
            Require(!canvas.HandleMaximizedCaptionButton(true, point), "the title bar fallback does not run in normal mode");
        }
        Console.WriteLine("PASS: Explorer-style caption buttons with client-area hit tests restore through title bar info.");
    }

    private sealed class ExplorerCaptionFixture : Form
    {
        internal Rectangle MinimizeArea;
        internal Rectangle CloseArea;

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x033F) // WM_GETTITLEBARINFOEX
            {
                const int buttonRects = sizeof(int) + 16 + 6 * sizeof(int);
                Marshal.StructureToPtr(new Native.Rect(MinimizeArea), message.LParam + buttonRects + 2 * 16, false);
                Marshal.StructureToPtr(new Native.Rect(CloseArea), message.LParam + buttonRects + 5 * 16, false);
                return;
            }
            if (message.Msg == 0x0084 && WindowState == FormWindowState.Maximized)
            {
                long packed = message.LParam.ToInt64();
                Point point = new(unchecked((short)packed), unchecked((short)(packed >> 16)));
                if (MinimizeArea.Contains(point) || CloseArea.Contains(point))
                {
                    message.Result = 1; // HTCLIENT
                    return;
                }
            }
            base.WndProc(ref message);
        }
    }

    private static void TestPanChord(RealWindowCanvas canvas, Form window, Rectangle original, Point withinAod)
    {
        PanChord input = canvas.PanChordInput!;
        Require(input.Installed, "DCA installs the left-right input hook");
        Point end = new(withinAod.X + 24, withinAod.Y + 20);
        Require(input.Handle(0x0204, withinAod) && input.Handle(0x0201, withinAod),
            "right then left is captured over an AoD");
        input.Handle(0x0200, end);
        Rectangle shifted = original;
        shifted.Offset(24, 20);
        PumpMessagesUntil(() => window.Bounds == shifted, "dragging across an AoD pans the real window");
        Require(input.Handle(0x0202, end), "the first release ends the pan");
        input.Handle(0x0200, new Point(end.X + 30, end.Y + 30));
        Require(input.Handle(0x0205, end), "the remaining release is also consumed");
        Require(input.Handle(0x0201, end) && input.Handle(0x0204, end), "left then right is also captured");
        Require(input.Handle(0x0205, withinAod) && input.Handle(0x0202, withinAod), "a second pan can finish normally");
        PumpMessagesUntil(() => window.Bounds == original, "the reverse pan restores the initial location");

        List<(MouseButtons Button, PanChord.ReplayAction Action)> replays = [];
        Queue<Action> posted = new();
        using PanChord isolated = new((point, _) => Native.OwnsPoint(window.Handle, point) ? window.Handle : 0,
            (button, action) => { replays.Add((button, action)); return action == PanChord.ReplayAction.Click ? 2u : 1u; },
            posted.Enqueue,
            _ => throw new InvalidOperationException("single clicks should not pan"), _ => { }, _ => { },
            () => throw new InvalidOperationException("test replay should not fail"), cursorPosition: () => withinAod);
        Require(isolated.Handle(0x0201, withinAod) && isolated.Handle(0x0202, withinAod) &&
            isolated.Handle(0x0204, withinAod) && isolated.Handle(0x0205, withinAod) && replays.Count == 0 &&
            posted.Count == 1, "quick left and right clicks queue a single drain");
        posted.Dequeue()();
        Require(replays.SequenceEqual([(MouseButtons.Left, PanChord.ReplayAction.Click),
            (MouseButtons.Right, PanChord.ReplayAction.Click)]), "quick clicks replay balanced down-up pairs");
        Require(isolated.Handle(0x0201, withinAod), "a potential single drag initially waits for a chord");
        isolated.Handle(0x0200, end);
        posted.Dequeue()();
        Require(replays[^1] == (MouseButtons.Left, PanChord.ReplayAction.Down) && !isolated.Handle(0x0202, end),
            "crossing the drag threshold replays the press and leaves later releases to Windows");
        Require(!isolated.Handle(0x0204, new Point(-50, -50)) && !isolated.Handle(0x0201, withinAod) &&
            !isolated.Handle(0x0202, withinAod) && !isolated.Handle(0x0205, new Point(-50, -50)),
            "a chord that begins outside DCA stays native");
        Console.WriteLine("PASS: two-button pan in both orders, single-click release, native drag and scope.");
    }

    private static void TestPanReplay()
    {
        const uint down = 0x0201, up = 0x0202, move = 0x0200;
        Point inside = new(20, 20), outside = new(500, 500);
        Point cursor = inside;
        nint RootAt(Point point) => point == outside ? 2 : 1;
        Queue<Action> posted = new();
        List<PanChord.ReplayAction> replays = [];
        int reportedFailures = 0;
        PanChord Create(Func<PanChord.ReplayAction, uint> send) => new(
            (point, _) => point == outside ? 0 : RootAt(point),
            (_, action) => { replays.Add(action); return send(action); }, posted.Enqueue,
            _ => throw new InvalidOperationException("single clicks must not pan"), _ => { }, _ => { },
            () => reportedFailures++, rootAt: RootAt, cursorPosition: () => cursor);

        PanChord? reentrant = null;
        using (reentrant = Create(action =>
        {
            Require(action == PanChord.ReplayAction.Click, "quick clicks are replayed as complete pairs");
            if (replays.Count == 1)
            {
                Require(reentrant!.Handle(down, inside) && reentrant.Handle(up, inside),
                    "a second click arriving during replay stays captured");
                Require(replays.Count == 1 && posted.Count == 0, "the second replay does not enter the first");
            }
            return 2;
        }))
        {
            Require(reentrant.Handle(down, inside) && reentrant.Handle(up, inside) &&
                replays.Count == 0 && posted.Count == 1, "capture returns before any replay");
            posted.Dequeue()();
            Require(replays.SequenceEqual([PanChord.ReplayAction.Click, PanChord.ReplayAction.Click]),
                "both clicks are sent in order");
        }

        replays.Clear();
        using (PanChord routing = Create(action => action == PanChord.ReplayAction.Click ? 2u : 1u))
        {
            Require(routing.Handle(down, inside), "drag press is captured");
            routing.Handle(move, new Point(100, 100));
            Require(routing.Handle(up, inside), "release before dispatch remains paired");
            posted.Dequeue()();
            Require(replays.SequenceEqual([PanChord.ReplayAction.Down, PanChord.ReplayAction.Up]),
                "an early release follows its press");
            replays.Clear();
            Require(routing.Handle(down, inside) && routing.Handle(up, inside), "second click queues");
            cursor = outside;
            posted.Dequeue()();
            Require(replays.Count == 0, "an unsent click is cancelled when the pointer leaves its target");
            cursor = inside;
        }

        using (PanChord partial = Create(_ => 1))
        {
            Require(partial.Handle(down, inside) && partial.Handle(up, inside), "partial-click case queues");
            posted.Dequeue()();
            Require(replays.SequenceEqual([PanChord.ReplayAction.Click, PanChord.ReplayAction.Up]) &&
                reportedFailures == 0, "partial native click is finished with a release");
        }

        replays.Clear();
        using (PanChord failed = Create(_ => 0))
        {
            Require(failed.Handle(down, inside) && failed.Handle(up, inside), "failure case queues");
            posted.Dequeue()();
            Require(reportedFailures == 1 && !failed.Handle(down, inside) && !failed.Handle(up, inside),
                "replay failure disables interception and lets native clicks through");
        }

        replays.Clear();
        PanChord? closing = null;
        using (closing = Create(action =>
        {
            if (action == PanChord.ReplayAction.Down)
            {
                cursor = outside;
                Require(closing!.Handle(up, outside), "release remains paired across a window boundary");
                closing.Dispose();
            }
            return 1;
        }))
        {
            Require(closing.Handle(down, inside), "closing case captures the press");
            closing.Handle(move, new Point(100, 100));
            posted.Dequeue()();
            Require(replays.SequenceEqual([PanChord.ReplayAction.Down, PanChord.ReplayAction.Up]),
                "closing during an in-flight down preserves its queued release");
        }
        Console.WriteLine("PASS: pan mouse replay returns before injection, serializes clicks, and balances releases.");
    }

    private static void TestHomeForegroundModes()
    {
        Rectangle workArea = new(0, 0, 800, 600);
        using Form window = new() { StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(50, 60, 350, 240) };
        window.Show();
        Native.Candidate target = new(window.Handle, (uint)Environment.ProcessId, "AoD", "test");
        foreach ((string mode, string stage, string call) in new[]
        {
            ("down", "ButtonDown", "ReturnToCanvas"), ("before", "BeforeOpen", "ReturnToCanvas"),
            ("after", "AfterOpen", "ReturnToCanvas"), ("after-z", "AfterOpen", "RaiseWindows"),
        })
        {
            string homePath = Path.Combine(Path.GetTempPath(), $"dca-front-{Guid.NewGuid():N}.json");
            try
            {
                using RealWindowCanvas canvas = new(workArea, [target], new RealWindowCanvas.Options(HomeFront: mode), homePath);
                canvas.Show();
                Application.DoEvents();
                MiniMap map = canvas.OwnedForms.OfType<MiniMap>().Single();
                using Form cover = new() { StartPosition = FormStartPosition.Manual, Bounds = workArea, ShowInTaskbar = false };
                cover.Show();
                Require(Native.SetWindowPos(window.Handle, cover.Handle, 0, 0, 0, 0,
                    Native.PreserveLocation | Native.PreserveSize | Native.NoActivate) && IsAbove(cover.Handle, window.Handle),
                    $"cover the AoD before testing {mode}");
                Control home = map.Controls["home"]!;
                SendMouse(home.Handle, 0x0204, 2, new Point(8, 8));
                SendMouse(home.Handle, 0x0205, 0, new Point(8, 8));
                PumpMessagesUntil(() => canvas.DescribeHomeFront().Contains($"{call} 終了", StringComparison.Ordinal) &&
                    canvas.DescribeHomeFront().Contains(" Opened ｜", StringComparison.Ordinal), $"run home foreground mode {mode}");
                string trace = canvas.DescribeHomeFront();
                int start = trace.IndexOf($" {call} 開始 ｜", StringComparison.Ordinal);
                Require(trace.IndexOf($" {stage} ｜", StringComparison.Ordinal) < start &&
                    (trace.IndexOf(" Opened ｜", StringComparison.Ordinal) < start) == mode.StartsWith("after", StringComparison.Ordinal) &&
                    (trace.IndexOf(" BeforeOpen ｜", StringComparison.Ordinal) > start) == (mode == "down"),
                    $"trace records the expected event order for {mode}");
                Require(IsAbove(window.Handle, cover.Handle), $"{mode} raises the AoD in isolation");
                ContextMenuStrip popup = map.HomeMenu!;
                if (mode != "after")
                    Require(popup.Visible, $"{mode} keeps the menu visible in isolation");
                Console.WriteLine($"HOME FRONT {mode}: AoD raised; menu {(popup.Visible ? "open" : "closed")}");
                if (popup.Visible)
                {
                    popup.Items[0].PerformClick();
                    Require(HomePosition.Load(homePath) is not null, $"{mode} can save home from the menu");
                    popup.Close();
                }
                Require(canvas.DescribeHomeFront().Contains(" Closed ｜", StringComparison.Ordinal), $"record menu closure for {mode}");
                canvas.Close();
            }
            finally { File.Delete(homePath); }
        }
        Console.WriteLine("PASS: four home menu foreground timings and diagnostic trace.");
    }

    private static void TestImmersiveMode()
    {
        Rectangle screen = new(0, 0, 800, 600);
        Rectangle taskbar = new(0, 0, 48, 600);
        Rectangle normal = new(48, 0, 752, 600);
        Rectangle original = new(120, 80, 390, 280);
        using Form aod = new() { StartPosition = FormStartPosition.Manual, Bounds = original, ShowInTaskbar = false };
        using Form other = new() { StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(550, 130, 180, 230), ShowInTaskbar = false };
        aod.Show();
        other.Show();
        Native.Candidate target = new(aod.Handle, (uint)Environment.ProcessId, "Immersion AoD", "test");
        ImmersiveLayout layout = new(screen, taskbar);
        List<bool> marks = [];
        bool Mark(nint _, bool fullscreen) { marks.Add(fullscreen); return true; }

        using (RealWindowCanvas canvas = new(normal, [target], immersive: layout, markFullscreen: Mark))
        {
            canvas.Show();
            Application.DoEvents();
            Require(canvas.Bounds == screen && marks.SequenceEqual([true]) && aod.Bounds == original,
                "immersive mode extends the workspace without moving the AoD");
            canvas.RefreshImmersive(canvas.Handle);
            ImmersiveLayer layer = Application.OpenForms.OfType<ImmersiveLayer>().Single();
            Require(layer.Visible && layer.Bounds == taskbar,
                $"the strip covers the taskbar while the canvas is active, actual {layer.Bounds}");
            Require(Native.OwnsPoint(layer.Handle, new Point(18, 220)),
                $"the strip owns the taskbar hit area, hit HWND {Native.RootWindowAt(new Point(18, 220))}, strip {layer.Handle}");
            canvas.RefreshImmersive(aod.Handle);
            Require(layer.Visible, "an active AoD keeps the strip visible");
            Require(Native.OwnsPoint(aod.Handle, new Point(180, 170)),
                $"native AoD input away from the taskbar, hit {Native.RootWindowAt(new Point(180, 170))}, AoD {aod.Handle}, DCA {canvas.Handle}");
            canvas.RefreshImmersive(other.Handle);
            Require(!layer.Visible, "switching to an unrelated window hides the strip");
            canvas.RefreshImmersive(aod.Handle);
            Require(layer.Visible, "returning to an AoD restores the strip");

            MiniMap map = canvas.OwnedForms.OfType<MiniMap>().Single();
            ((Button)map.Controls["leaveFullscreen"]!).PerformClick();
            Require(canvas.Bounds == normal && layer.IsDisposed && marks.SequenceEqual([true, false]) &&
                aod.Bounds == original && !map.Controls["leaveFullscreen"]!.Visible,
                "leaving fullscreen removes DCA coverage and restores the normal view");
            canvas.Close();
        }

        marks.Clear();
        using (RealWindowCanvas canvas = new(normal, [target], immersive: layout, markFullscreen: Mark))
        {
            canvas.Show();
            Application.DoEvents();
            canvas.RefreshImmersive(canvas.Handle);
            ImmersiveLayer layer = Application.OpenForms.OfType<ImmersiveLayer>().Single();
            Require(canvas.MoveCanvas(Viewport.Home.Pan(100, 32)) && aod.Bounds != original,
                "the AoD moves in the fullscreen workspace");
            canvas.Close();
            Require(layer.IsDisposed && marks.SequenceEqual([true, false]) && aod.Bounds == original,
                "normal exit cleans up fullscreen coverage and restores the AoD");
        }
        using (RealWindowCanvas canvas = new(normal, [target], immersive: layout, markFullscreen: (_, _) => false))
        {
            canvas.Show();
            Application.DoEvents();
            Require(canvas.Bounds == normal && !Application.OpenForms.OfType<ImmersiveLayer>().Any(),
                "a failed fullscreen declaration falls back to the regular workspace");
            canvas.Close();
        }
        Console.WriteLine("PASS: immersive coverage, foreground switching, fallback and workspace restore.");
    }

    private static void DragMap(MiniMap map, Point first, Point last, MouseButtons button = MouseButtons.Right)
    {
        int buttonMask = button == MouseButtons.Right ? 2 : 1;
        SendMouse(map.Handle, button == MouseButtons.Right ? 0x0204u : 0x0201u, (nuint)buttonMask, first);
        SendMouse(map.Handle, 0x0200, (nuint)buttonMask, last);
        SendMouse(map.Handle, button == MouseButtons.Right ? 0x0205u : 0x0202u, 0, last);
    }

    private static void AnswerExitPrompt(MiniMap map, DialogResult answer, Func<bool>? conditionWhileVisible = null)
    {
        nint owner = map.Handle;
        bool answered = false;
        bool conditionReached = conditionWhileVisible is null;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        using System.Windows.Forms.Timer timer = new() { Interval = 25 };
        timer.Tick += (_, _) =>
        {
            nint dialog = Native.GetWindow(owner, 6); // GW_ENABLEDPOPUP
            if (dialog == 0 || dialog == owner || !Native.IsWindowVisible(dialog))
                return;
            conditionReached = conditionWhileVisible?.Invoke() ?? true;
            if (!conditionReached && System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < 2)
                return;
            answered = true;
            timer.Stop();
            SendMessageW(dialog, 0x0111, (nuint)answer, 0); // WM_COMMAND
        };
        timer.Start();
        ((Button)map.Controls["exit"]!).PerformClick();
        Require(answered, "the minimap power button shows a confirmation dialog");
        Require(conditionReached, "the AoD is raised while the exit prompt is still visible");
    }

    private static void TestAutomaticExpansion(RestackLimitedWindow first, Form second, Native.Candidate left,
        Native.Candidate right, Rectangle originalLeft, Rectangle originalRight)
    {
        second.MaximumSize = new Size(550, 430);
        using RealWindowCanvas canvas = new(new Rectangle(0, 0, 800, 600), [left, right]);
        canvas.Show();
        Application.DoEvents();
        Point anchor = new(60, 450);
        Viewport large = Viewport.Home.Zoom(anchor, 2);
        Size leftTarget = large.Project(originalLeft).Size;
        Size rightTarget = large.Project(originalRight).Size;
        List<Size> leftChanges = [], rightChanges = [];
        first.SizeChanged += (_, _) => leftChanges.Add(first.Size);
        second.SizeChanged += (_, _) => rightChanges.Add(second.Size);

        Require(canvas.MoveCanvas(large) &&
            leftChanges.SequenceEqual([first.MaximumSize, leftTarget]) &&
            rightChanges.SequenceEqual([second.MaximumSize, rightTarget]),
            "normal measurements and expansion are applied to both previously unknown windows");
        Require(canvas.DescribeDimensions().Contains("上限を超える拡大 オン"), "automatic mode is enabled by default");

        first.EnforceMaximumOnRestack = true;
        canvas.ReturnToCanvas();
        Application.DoEvents();
        Require(first.Size == leftTarget && second.Size == rightTarget, "reactivation keeps expanded dimensions");
        Require(canvas.MoveCanvas(large.Pan(80, 0)) &&
            first.Size == leftTarget && second.Size == rightTarget, "both expanded windows maintain their sizes on a pan");

        Require(canvas.MoveCanvas(Viewport.Home.Zoom(anchor, .5f)) && first.Size == first.MinimumSize,
            "automatic expansion keeps the normal minimum size at low zoom");
        leftChanges.Clear();
        rightChanges.Clear();
        Require(canvas.MoveCanvas(large) && leftChanges.SequenceEqual([leftTarget]) &&
            rightChanges.SequenceEqual([rightTarget]),
            "both known maximum sizes are bypassed with one size update per window");

        first.WindowState = FormWindowState.Minimized;
        Require(canvas.MoveCanvas(Viewport.Home) && Native.IsIconic(left.Handle),
            "a hidden target stays minimized during a camera change");
        first.WindowState = FormWindowState.Normal;
        canvas.DescribeDimensions();
        Require(first.Bounds == originalLeft, "a window restored from the taskbar uses the current viewport");
        Require(canvas.MoveCanvas(large) && first.Size == leftTarget && second.Size == rightTarget,
            "automatic expansion continues for both restored and visible windows");

        canvas.Close();
        Require(Native.GetWindowRect(left.Handle, out Native.Rect endLeft) && endLeft.Bounds == originalLeft &&
            Native.GetWindowRect(right.Handle, out Native.Rect endRight) && endRight.Bounds == originalRight,
            "closing DCA restores both original positions and sizes after expansion");
        Console.WriteLine("PASS: multiple automatic expansions, single updates, minimum size, minimize and exit restore.");
    }

    private static void PumpMessagesUntil(Func<bool> reached, string description, int seconds = 2)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        do
        {
            Application.DoEvents();
            if (reached())
                return;
            Thread.Sleep(5);
        }
        while (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds < seconds);
        Require(reached(), description);
    }

    private static bool IsAbove(nint upper, nint lower)
    {
        for (nint next = Native.GetWindow(upper, 2); next != 0; next = Native.GetWindow(next, 2)) // GW_HWNDNEXT
            if (next == lower)
                return true;
        return false;
    }

    private sealed class RestackLimitedWindow : Form
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct WindowPosition
        {
            internal nint Window, After;
            internal int X, Y, Width, Height;
            internal uint Flags;
        }

        internal bool EnforceMaximumOnRestack;

        protected override void WndProc(ref Message message)
        {
            // Simulate an app that revalidates its current size during a Z-order update.
            if (EnforceMaximumOnRestack && message.Msg == 0x0046)
            {
                WindowPosition position = Marshal.PtrToStructure<WindowPosition>(message.LParam);
                if ((position.Flags & (Native.PreserveSize | Native.PreserveZOrder)) == Native.PreserveSize &&
                    (Width > MaximumSize.Width || Height > MaximumSize.Height))
                {
                    position.Flags &= ~Native.PreserveSize;
                    position.Width = Math.Min(Width, MaximumSize.Width);
                    position.Height = Math.Min(Height, MaximumSize.Height);
                    Marshal.StructureToPtr(position, message.LParam, false);
                }
            }
            base.WndProc(ref message);
        }
    }

    private static void SendMouse(nint handle, uint message, nuint keys, Point at) =>
        SendMessageW(handle, message, keys, (nint)(at.X | at.Y << 16));

    private static void Require(bool condition, string name)
    {
        if (!condition)
            throw new InvalidOperationException(name);
    }

    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateDesktopW(string name, nint device, nint devMode, uint flags,
        uint access, nint security);
    [DllImport("user32", SetLastError = true)] private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32", ExactSpelling = true)]
    private static extern nint SendMessageW(nint handle, uint message, nuint keys, nint point);
    [DllImport("user32")] private static extern void NotifyWinEvent(uint kind, nint handle, int objectId, int childId);
}
