using System.Runtime.InteropServices;

namespace DesktopCanvas;

internal readonly record struct ImmersiveLayout(Rectangle Screen, Rectangle Taskbar)
{
    internal static ImmersiveLayout? Find(Screen screen)
    {
        AppBarData data = new() { Size = (uint)Marshal.SizeOf<AppBarData>() };
        const uint getTaskbarPos = 5; // ABM_GETTASKBARPOS
        if (SHAppBarMessage(getTaskbarPos, ref data) == 0)
            return null;
        Rectangle taskbar = Rectangle.Intersect(screen.Bounds, data.Bounds.Bounds);
        return taskbar.Width > 0 && taskbar.Height > 0 && taskbar != screen.Bounds
            ? new ImmersiveLayout(screen.Bounds, taskbar) : null;
    }

    internal static bool MarkFullscreen(nint window, bool fullscreen)
    {
        object? instance = null;
        try
        {
            Type taskbarList = Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11D0-958A-006097C9A090"))!;
            instance = Activator.CreateInstance(taskbarList);
            return instance is ITaskbarList2 taskbar && taskbar.HrInit() >= 0 &&
                taskbar.MarkFullscreenWindow(window, fullscreen) >= 0;
        }
        catch (COMException)
        {
            return false;
        }
        finally
        {
            if (instance is not null)
                Marshal.ReleaseComObject(instance);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        internal uint Size;
        internal nint Window;
        internal uint Callback, Edge;
        internal Native.Rect Bounds;
        internal nint Parameter;
    }

    [ComImport, Guid("602D4995-B13A-429B-A66E-1935E44F4317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList2
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(nint window);
        [PreserveSig] int DeleteTab(nint window);
        [PreserveSig] int ActivateTab(nint window);
        [PreserveSig] int SetActiveAlt(nint window);
        [PreserveSig] int MarkFullscreenWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
    }

    [DllImport("shell32.dll")]
    private static extern nuint SHAppBarMessage(uint message, ref AppBarData data);
}

internal sealed class ImmersiveLayer : Form
{
    private readonly Rectangle taskbar;
    private readonly Action<Graphics, Rectangle> draw;

    internal ImmersiveLayer(Rectangle taskbar, Action<Graphics, Rectangle> draw)
    {
        this.taskbar = taskbar;
        this.draw = draw;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Bounds = taskbar;
        TopMost = true;
        DoubleBuffered = true;
        AccessibleName = "DCAの全画面マスク";
    }

    internal void ShowOverTaskbar()
    {
        FitTaskbar();
        Show();
        FitTaskbar();
    }

    private void FitTaskbar() => Native.SetWindowPos(Handle, new nint(-1), taskbar.X, taskbar.Y,
        taskbar.Width, taskbar.Height, Native.NoActivate | Native.PreserveOwnerOrder | Native.SkipChangingNotification);

    protected override bool ShowWithoutActivation => true;

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0021) // WM_MOUSEACTIVATE
            message.Result = 4; // MA_NOACTIVATEANDEAT
        else
            base.WndProc(ref message);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        draw(e.Graphics, Bounds);
    }
}
