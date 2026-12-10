using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopCanvas;

internal static class Native
{
    private const uint LeftDown = 0x0201, LeftUp = 0x0202, MouseWheel = 0x020A, MouseMove = 0x0200;
    private const uint SkipInvisibleDisabledTransparent = 7;
    internal const uint PreserveZOrder = 0x0004, NoActivate = 0x0010, PreserveSize = 0x0001,
        PreserveLocation = 0x0002, PreserveOwnerOrder = 0x0200, SkipChangingNotification = 0x0400,
        AsyncPosition = 0x4000;
    private const uint SourceRect = 0x2, DestinationRect = 0x1, Visible = 0x8;
    internal enum Region { Client, Title, ResizeCorner, Minimize, Maximize, Close, Frame, Unavailable }
    internal const uint MoveSizeStart = 0x000A, MoveSizeEnd = 0x000B;
    internal delegate void WindowEvent(nint hook, uint kind, nint window, int objectId, int childId,
        uint eventThread, uint eventTime);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        internal int Left, Top, Right, Bottom;
        internal readonly Rectangle Bounds => Rectangle.FromLTRB(Left, Top, Right, Bottom);

        internal Rect(Rectangle rectangle) =>
            (Left, Top, Right, Bottom) = (rectangle.Left, rectangle.Top, rectangle.Right, rectangle.Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Placement
    {
        internal uint Length, Flags, ShowCommand;
        internal Point Min, Max;
        internal Rect Normal;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThumbnailProperties
    {
        internal uint Flags;
        internal Rect Destination, Source;
        internal byte Opacity;
        internal int IsVisible, ClientOnly;
    }

    internal sealed record Candidate(nint Handle, uint ProcessId, string Title, string ProcessName,
        bool ExperimentalInput = false)
    {
        public override string ToString() => $"{Title}  ({ProcessName})";
    }

    internal static List<Candidate> ListWindows(Rectangle workArea, uint fixtureProcessId)
    {
        List<Candidate> candidates = [];
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle) || IsIconic(handle) || GetWindow(handle, 4) != 0 ||
                (GetWindowLongW(handle, -20) & 0x80) != 0 || !TryFrame(handle, out Rectangle frame) ||
                !frame.IntersectsWith(workArea) ||
                DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
            GetWindowThreadProcessId(handle, out uint pid);
            if (pid == Environment.ProcessId)
                return true;
            string title = WindowTitle(handle);
            if (title.Length == 0)
                return true;
            try
            {
                using Process process = Process.GetProcessById((int)pid);
                string name = process.ProcessName.ToLowerInvariant();
                if (handle != GetShellWindow())
                    candidates.Add(new(handle, pid, title, pid == fixtureProcessId ? "入力テスト" : name,
                        pid == fixtureProcessId || name is "notepad" or "chrome" or "msedge"));
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                System.ComponentModel.Win32Exception) { }
            return true;
        }, 0);
        return candidates;
    }

    internal static bool IsSameWindow(Candidate candidate) =>
        GetWindowThreadProcessId(candidate.Handle, out uint pid) != 0 && pid == candidate.ProcessId;

    internal static bool IsTarget(Candidate candidate) => IsSameWindow(candidate);

    internal static bool CanResize(nint handle) =>
        !IsIconic(handle) && !IsZoomed(handle) && (GetWindowLongW(handle, -16) & 0x40000) != 0;

    internal static Region HitRegion(Candidate candidate, Point screen)
    {
        if (!IsTarget(candidate))
            return Region.Unavailable;
        return HitRegion(candidate.Handle, screen);
    }

    private static Region HitRegion(nint handle, Point screen)
    {
        // The source app knows where its own title and maximize button are.
        if (SendMessageTimeoutW(handle, 0x0084, 0, PackPoint(screen), 0x0022, 25, out nuint hit) == 0)
            return Region.Unavailable;
        return (int)hit switch
        {
            1 => Region.Client,
            2 => Region.Title,
            8 => Region.Minimize,
            9 => Region.Maximize,
            17 => Region.ResizeCorner,
            20 => Region.Close,
            _ => Region.Frame,
        };
    }

    internal static Region CaptionButtonAt(Candidate candidate, Point screen)
    {
        nint leaf = WindowFromPoint(screen);
        if (GetAncestor(leaf, 2) != candidate.Handle || !IsTarget(candidate))
            return Region.Unavailable;

        // Explorer can host its caption input in a child HWND.
        if (candidate.ProcessName == "explorer" && leaf != candidate.Handle &&
            GetWindowThreadProcessId(leaf, out uint pid) != 0 && pid == candidate.ProcessId)
        {
            Region childButton = HitRegion(leaf, screen);
            if (childButton is Region.Minimize or Region.Maximize or Region.Close)
                return childButton;
        }

        Region button = HitRegion(candidate.Handle, screen);
        if (button is Region.Minimize or Region.Maximize or Region.Close || candidate.ProcessName != "explorer")
            return button;

        TitleBarInfoEx titleBar = new() { Size = (uint)Marshal.SizeOf<TitleBarInfoEx>() };
        const uint getTitleBarInfoEx = 0x033F;
        if (SendTitleBarInfo(candidate.Handle, getTitleBarInfoEx, 0, ref titleBar, 0x0022, 25, out _) == 0)
            return button;
        if (titleBar.ContainsButton(3, screen))
            return Region.Maximize;
        if (titleBar.ContainsButton(2, screen))
            return Region.Minimize;
        return titleBar.ContainsButton(5, screen) ? Region.Close : button;
    }

    [System.Runtime.CompilerServices.InlineArray(6)]
    private struct TitleBarStates { private uint first; }

    [System.Runtime.CompilerServices.InlineArray(6)]
    private struct TitleBarRects { private Rect first; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TitleBarInfoEx
    {
        internal uint Size;
        private Rect titleBar;
        private TitleBarStates states;
        private TitleBarRects buttons;

        internal readonly bool ContainsButton(int index, Point point)
        {
            const uint unavailable = 0x1, invisible = 0x8000, offscreen = 0x10000;
            return (states[index] & (unavailable | invisible | offscreen)) == 0 &&
                buttons[index].Bounds.Contains(point);
        }
    }

    internal static void RestoreMaximizedWindow(Candidate candidate)
    {
        if (IsTarget(candidate) && IsZoomed(candidate.Handle) && !IsIconic(candidate.Handle))
            PostMessageW(candidate.Handle, 0x0112, 0xF120, 0); // WM_SYSCOMMAND, SC_RESTORE
    }

    private static string WindowTitle(nint handle)
    {
        StringBuilder title = new(512);
        GetWindowTextW(handle, title, title.Capacity);
        return title.ToString();
    }

    internal static bool TryFrame(nint handle, out Rectangle frame)
    {
        if (DwmGetWindowAttribute(handle, 9, out Rect rect, Marshal.SizeOf<Rect>()) != 0 &&
            !GetWindowRect(handle, out rect))
        {
            frame = default;
            return false;
        }
        frame = rect.Bounds;
        return frame.Width > 0 && frame.Height > 0;
    }

    internal static bool TryPlacement(nint handle, out Placement placement)
    {
        placement = new() { Length = (uint)Marshal.SizeOf<Placement>() };
        return GetWindowPlacement(handle, ref placement);
    }

    internal static bool UpdateThumbnail(nint thumbnail, Rectangle destination, Rectangle source)
    {
        ThumbnailProperties properties = new()
        {
            Flags = Visible | (destination.IsEmpty ? 0 : DestinationRect | SourceRect),
            IsVisible = destination.IsEmpty ? 0 : 1,
            Destination = new(destination),
            Source = new(source),
        };
        return DwmUpdateThumbnailProperties(thumbnail, ref properties) == 0;
    }

    internal static bool RouteMouse(Candidate window, Point screen, int? delta)
    {
        if (!IsTarget(window))
            return false;

        nint target = window.Handle;
        Point client = screen;
        for (int depth = 0; depth < 16; depth++)
        {
            client = screen;
            if (!ScreenToClient(target, ref client) || !GetClientRect(target, out Rect bounds) ||
                !bounds.Bounds.Contains(client))
                return false;
            nint child = ChildWindowFromPointEx(target, client, SkipInvisibleDisabledTransparent);
            if (child == 0 || child == target)
                break;
            GetWindowThreadProcessId(child, out uint childPid);
            if (childPid != window.ProcessId)
                break;
            if (depth == 15)
                return false;
            target = child;
        }

        if (delta is int wheel)
            return Send(target, MouseWheel, (nuint)((uint)(ushort)wheel << 16), PackPoint(screen));

        nint point = PackPoint(client);
        if (!Send(target, MouseMove, 0, point))
            return false;
        bool down = Send(target, LeftDown, 1, point);
        bool up = Send(target, LeftUp, 0, point);
        return down && up;
    }

    internal static bool TryActivate(Candidate window) =>
        IsTarget(window) && (GetForegroundWindow() == window.Handle ||
            SetForegroundWindow(window.Handle) && GetForegroundWindow() == window.Handle);

    internal static bool OwnsPoint(Candidate candidate, Point point) =>
        IsTarget(candidate) && OwnsPoint(candidate.Handle, point);

    internal static bool OwnsPoint(nint window, Point point) => RootWindowAt(point) == window;

    internal static nint RootWindowAt(Point point) => GetAncestor(WindowFromPoint(point), 2);

    internal static nint RootOwner(nint window) => GetAncestor(window, 3);

    internal delegate nint MouseHook(int code, nuint message, nint data);

    internal static nint InstallMouseHook(MouseHook callback) =>
        SetWindowsHookExW(14, callback, GetModuleHandleW(null), 0); // WH_MOUSE_LL

    internal static bool MouseChordModifierDown() =>
        GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x11) < 0 || GetAsyncKeyState(0x12) < 0;

    internal static int? ReadMouseIntegrity(uint processId)
    {
        using var process = OpenProcess(0x1000, false, processId); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid || !OpenProcessToken(process, 8, out var token)) // TOKEN_QUERY
            return null;
        using (token)
        {
            const int integrityLevel = 25; // TokenIntegrityLevel
            GetTokenInformation(token, integrityLevel, 0, 0, out int bytes);
            if (bytes <= 0)
                return null;
            nint buffer = Marshal.AllocHGlobal(bytes);
            try
            {
                if (!GetTokenInformation(token, integrityLevel, buffer, bytes, out _))
                    return null;
                nint sid = Marshal.ReadIntPtr(buffer);
                int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                return count > 0 ? Marshal.ReadInt32(GetSidSubAuthority(sid, count - 1)) : null;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    internal static List<nint> BrowserPopups(Candidate candidate)
    {
        List<nint> popups = [];
        EnumWindows((window, _) =>
        {
            if (window == candidate.Handle || !IsWindowVisible(window) ||
                GetAncestor(window, 3) != candidate.Handle)
                return true;
            GetWindowThreadProcessId(window, out uint pid);
            if (pid == candidate.ProcessId)
                popups.Add(window);
            return true;
        }, 0);
        return popups;
    }

    internal static bool TryAlignPopup(nint window, Rectangle surface, Point source, Point visual)
    {
        if (!GetWindowRect(window, out Rect native))
            return false;
        Rectangle bounds = native.Bounds;
        // A context menu opens beside the native click, or flips at a screen edge.
        Rectangle hitArea = Rectangle.Inflate(bounds, 24, 24);
        if (!hitArea.Contains(source) || bounds.Width > surface.Width || bounds.Height > surface.Height)
            return false;
        int left = Math.Clamp(bounds.Left + visual.X - source.X, surface.Left, surface.Right - bounds.Width);
        int top = Math.Clamp(bounds.Top + visual.Y - source.Y, surface.Top, surface.Bottom - bounds.Height);
        return SetWindowPos(window, 0, left, top, 0, 0, PreserveZOrder | PreserveSize | NoActivate | AsyncPosition);
    }

    internal static bool TrySendPointer(Rectangle desktop, Point start, Point finish, MouseButtons button,
        int wheel, Point returnTo)
    {
        if (!desktop.Contains(start) || !desktop.Contains(finish) || !desktop.Contains(returnTo))
            return false;
        const uint move = 0x0001 | 0x4000 | 0x8000;
        Input Position(Point point) => new()
        {
            Mouse = new MouseInput
            {
                X = NormalizePointer(point.X - desktop.X, desktop.Width),
                Y = NormalizePointer(point.Y - desktop.Y, desktop.Height),
                Flags = move,
            },
        };
        static Input Event(uint flags, int data = 0) => new()
        {
            Mouse = new MouseInput { Flags = flags, Data = data },
        };
        Input[] inputs;
        if (wheel != 0)
            inputs = [Position(start), Event(0x0800, wheel), Position(returnTo)];
        else
        {
            uint down = button == MouseButtons.Right ? 0x0008u : 0x0002u;
            uint up = button == MouseButtons.Right ? 0x0010u : 0x0004u;
            inputs = start == finish
                ? [Position(start), Event(down), Event(up), Position(returnTo)]
                : [Position(start), Event(down), Position(finish), Event(up), Position(returnTo)];
        }
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        // A partial write must not leave an injected mouse button held down.
        if (sent != 0 && sent < inputs.Length)
        {
            uint up = button == MouseButtons.Right ? 0x0010u : 0x0004u;
            Input[] cleanup = wheel == 0 && sent >= 2 && sent < inputs.Length - 1
                ? [Event(up), Position(returnTo)] : [Position(returnTo)];
            SendInput((uint)cleanup.Length, cleanup, Marshal.SizeOf<Input>());
        }
        return sent == inputs.Length;
    }

    internal static int NormalizePointer(int offset, int length) =>
        (int)((2L * offset + 1) * 65536 / (2L * length));

    internal static bool ReplayPanButton(MouseButtons button, bool sendDown, bool sendUp)
    {
        Input down = new() { Mouse = new MouseInput { Flags = button == MouseButtons.Right ? 0x0008u : 0x0002u } };
        Input up = new() { Mouse = new MouseInput { Flags = button == MouseButtons.Right ? 0x0010u : 0x0004u } };
        Input[] inputs = sendDown ? (sendUp ? [down, up] : [down]) : [up];
        int size = Marshal.SizeOf<Input>();
        uint sent = SendInput((uint)inputs.Length, inputs, size);
        if (sendDown && sendUp && sent == 1)
            return SendInput(1, [up], size) == 1;
        return sent == inputs.Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        internal uint Type;
        internal MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        internal int X, Y, Data;
        internal uint Flags, Time;
        internal nuint Extra;
    }

    private static nint PackPoint(Point point) => (nint)(int)((uint)(ushort)point.X | ((uint)(ushort)point.Y << 16));

    private static bool Send(nint window, uint message, nuint wParam, nint lParam) =>
        SendMessageTimeoutW(window, message, wParam, lParam, 0x0022, 150, out _) != 0;

    internal static string WallpaperPath()
    {
        StringBuilder path = new(32768);
        return SystemParametersInfoW(0x0073, (uint)path.Capacity, path, 0) ? path.ToString() : "";
    }

    private delegate bool EnumWindow(nint handle, nint parameter);
    [DllImport("user32")] private static extern bool EnumWindows(EnumWindow callback, nint parameter);
    [DllImport("user32")] internal static extern nint GetWindow(nint window, uint command);
    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32", ExactSpelling = true)] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32")] internal static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] internal static extern bool IsIconic(nint window);
    [DllImport("user32")] internal static extern bool IsZoomed(nint window);
    [DllImport("user32")] internal static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint window, StringBuilder text, int length);
    [DllImport("user32")] internal static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32")] internal static extern uint GetDpiForWindow(nint window);
    [DllImport("user32")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32")] private static extern bool GetWindowPlacement(nint window, ref Placement placement);
    [DllImport("user32")] internal static extern bool SetWindowPlacement(nint window, in Placement placement);
    [DllImport("user32")] internal static extern nint BeginDeferWindowPos(int windows);
    [DllImport("user32")] internal static extern nint DeferWindowPos(nint batch, nint window, nint after,
        int x, int y, int width, int height, uint flags);
    [DllImport("user32")] internal static extern bool EndDeferWindowPos(nint batch);
    [DllImport("user32")] internal static extern nint SetWinEventHook(uint eventMin, uint eventMax,
        nint module, WindowEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32")] internal static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")] internal static extern bool SetWindowPos(nint window, nint after, int x, int y,
        int width, int height, uint flags);
    [DllImport("user32")] internal static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32")] private static extern nint WindowFromPoint(Point point);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? module);
    [DllImport("user32", ExactSpelling = true)]
    private static extern nint SetWindowsHookExW(int id, MouseHook callback, nint module, uint thread);
    [DllImport("user32")] internal static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32")] internal static extern nint CallNextHookEx(nint hook, int code, nuint message, nint data);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32")] private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(
        uint access, bool inherit, uint pid);
    [DllImport("advapi32")] private static extern bool OpenProcessToken(
        Microsoft.Win32.SafeHandles.SafeProcessHandle process, uint access,
        out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);
    [DllImport("advapi32")] private static extern bool GetTokenInformation(
        Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, int type, nint data, int size, out int required);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthority(nint sid, int index);
    [DllImport("user32")] private static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] private static extern bool ScreenToClient(nint window, ref Point point);
    [DllImport("user32")] private static extern nint ChildWindowFromPointEx(nint window, Point point, uint flags);
    [DllImport("user32", ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nuint wParam, nint lParam,
        uint flags, uint timeout, out nuint result);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW", ExactSpelling = true)]
    private static extern nint SendTitleBarInfo(nint window, uint message, nuint wParam, ref TitleBarInfoEx info,
        uint flags, uint timeout, out nuint result);
    [DllImport("user32", ExactSpelling = true)]
    private static extern bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SystemParametersInfoW(uint action, uint length, StringBuilder buffer, uint flags);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint window, uint attribute,
        out Rect value, int size);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint window, uint attribute,
        out int value, int size);
    [DllImport("dwmapi")] internal static extern int DwmRegisterThumbnail(nint dest, nint source, out nint thumbnail);
    [DllImport("dwmapi")] internal static extern int DwmFlush();
    [DllImport("dwmapi")] internal static extern int DwmUnregisterThumbnail(nint thumbnail);
    [DllImport("dwmapi")] internal static extern int DwmQueryThumbnailSourceSize(nint thumbnail, out Size size);
    [DllImport("dwmapi")] private static extern int DwmUpdateThumbnailProperties(nint thumbnail,
        ref ThumbnailProperties properties);
}
