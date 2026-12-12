using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace DesktopCanvas;

internal sealed class WebWallpaperBackdrop(Action<string> reportFailure, Action refreshWindowOrder,
    string? profilePath = null, bool offlineProbe = false) : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private CoreWebView2Environment? environment;
    private CoreWebView2CompositionController? controller;
    private CompositionSurface? surface;
    private Rectangle bounds;
    private bool visible;
    private bool updatingVisibility;
    private bool disposed;

    internal bool IsReady { get; private set; }
    internal bool IsVisible => IsReady && controller?.IsVisible == true;
    internal bool IsSuspended => IsReady && controller?.CoreWebView2.IsSuspended == true;
    internal string? Failure { get; private set; }
    internal IEnumerable<int> ProcessIds => environment?.GetProcessInfos().Select(info => info.ProcessId) ?? [];

    internal async Task StartAsync(nint owner)
    {
        CancellationToken cancellation = lifetime.Token;
        try
        {
            string profile = profilePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DesktopCanvas", "WebWallpaper");
            Directory.CreateDirectory(profile);
            environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            cancellation.ThrowIfCancellationRequested();
            CoreWebView2CompositionController opened = await environment.CreateCoreWebView2CompositionControllerAsync(owner);
            if (disposed)
            {
                opened.Close();
                return;
            }
            controller = opened;
            controller.IsVisible = false;
            controller.Bounds = bounds;
            surface = new CompositionSurface(owner);

            CoreWebView2 web = controller.CoreWebView2;
            web.IsMuted = true;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.IsWebMessageEnabled = false;
            // NavigateToString starts one data document. Block subsequent navigation.
            bool loadingDocument = true;
            web.NavigationStarting += (_, e) =>
                e.Cancel = !loadingDocument || !e.Uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase);
            web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            web.WebResourceRequested += (_, e) =>
                e.Response = environment.CreateWebResourceResponse(Stream.Null, 403, "Forbidden", "");
            web.NewWindowRequested += (_, e) => e.Handled = true;
            web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            web.DownloadStarting += (_, e) => e.Cancel = true;
            web.ProcessFailed += (_, e) => Fail($"WebView2 の描画が停止しました（{e.ProcessFailedKind}）。");
            if (offlineProbe)
            {
                await web.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
                await web.CallDevToolsProtocolMethodAsync("Network.emulateNetworkConditions",
                    """{"offline":true,"latency":0,"downloadThroughput":0,"uploadThroughput":0}""");
            }
            using Stream page = typeof(WebWallpaperBackdrop).Assembly
                .GetManifestResourceStream("DesktopCanvas.web-wallpaper.html")
                ?? throw new InvalidOperationException("同梱のWeb壁紙が見つかりません。");
            using StreamReader reader = new(page);
            string html = reader.ReadToEnd();
            cancellation.ThrowIfCancellationRequested();
            TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs> loaded = new();
            web.NavigationCompleted += (_, e) =>
            {
                loadingDocument = false;
                loaded.TrySetResult(e);
            };
            // Let Chromium render while it loads, then attach the visual when the wallpaper is ready.
            controller.IsVisible = true;
            refreshWindowOrder();
            web.NavigateToString(html);
            CoreWebView2NavigationCompletedEventArgs result = await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellation);
            if (!result.IsSuccess)
                throw new InvalidOperationException($"同梱のWeb壁紙を読み込めませんでした（{result.WebErrorStatus}）。");

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            while (await web.ExecuteScriptAsync("window.dcaWallpaperFrames >= 2") != "true")
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(15))
                    throw new TimeoutException("同梱のWeb壁紙の描画を確認できませんでした。");
                await Task.Delay(200, cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            controller.RootVisualTarget = surface.Visual;
            surface.Commit();
            IsReady = true;
            UpdateVisibility();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            Fail(error.Message);
        }
    }

    internal Task<string> EvaluateAsync(string script) => controller!.CoreWebView2.ExecuteScriptAsync(script);

    internal void Present(Rectangle bounds, bool visible)
    {
        if (disposed)
            return;
        if (this.bounds != bounds)
        {
            this.bounds = bounds;
            if (controller is not null)
            {
                controller.Bounds = bounds;
                controller.NotifyParentWindowPositionChanged();
            }
        }
        if (this.visible == visible)
            return;
        this.visible = visible;
        UpdateVisibility();
    }

    private async void UpdateVisibility()
    {
        if (!IsReady || disposed || controller is null || updatingVisibility)
            return;
        updatingVisibility = true;
        try
        {
            CoreWebView2CompositionController current = controller;
            bool target;
            do
            {
                target = visible;
                if (target)
                {
                    current.CoreWebView2.Resume();
                    current.IsVisible = true;
                    refreshWindowOrder();
                }
                else
                {
                    current.IsVisible = false;
                    if (!await current.CoreWebView2.TrySuspendAsync())
                        Fail("WebView2 の一時停止ができませんでした。");
                }
            }
            while (!disposed && target != visible);
        }
        catch (Exception error) { Fail(error.Message); }
        finally { updatingVisibility = false; }
    }

    private void Fail(string message)
    {
        if (disposed)
            return;
        Failure = message;
        Dispose();
        reportFailure(message);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        IsReady = false;
        lifetime.Cancel();
        lifetime.Dispose();
        try { controller?.Close(); }
        finally { surface?.Dispose(); }
    }

    private sealed class CompositionSurface : IDisposable
    {
        private IDCompositionDevice? device;
        private IDCompositionTarget? target;
        private object? visual;

        internal object Visual => visual!;

        internal CompositionSurface(nint owner)
        {
            try
            {
                Marshal.ThrowExceptionForHR(DCompositionCreateDevice(0, typeof(IDCompositionDevice).GUID, out device));
                device.CreateTargetForHwnd(owner, true, out target);
                device.CreateVisual(out visual);
                target.SetRoot(visual);
                Commit();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Commit() => device!.Commit();

        public void Dispose()
        {
            if (visual is not null)
                Marshal.ReleaseComObject(visual);
            if (target is not null)
                Marshal.ReleaseComObject(target);
            if (device is not null)
                Marshal.ReleaseComObject(device);
        }

        [DllImport("dcomp.dll", ExactSpelling = true)]
        private static extern int DCompositionCreateDevice(nint dxgiDevice, in Guid iid, out IDCompositionDevice device);

        // Methods are in dcomp.h vtable order, including the two unused slots.
        [ComImport, Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDCompositionDevice
        {
            void Commit();
            void WaitForCommitCompletion();
            void GetFrameStatistics(nint statistics);
            void CreateTargetForHwnd(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool topmost, out IDCompositionTarget target);
            void CreateVisual([MarshalAs(UnmanagedType.IUnknown)] out object visual);
        }

        [ComImport, Guid("EACDD04C-117E-4E17-88F4-D1B12B0E3D89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDCompositionTarget
        {
            void SetRoot([MarshalAs(UnmanagedType.IUnknown)] object visual);
        }
    }
}
