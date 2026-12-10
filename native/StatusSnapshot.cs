using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace DesktopCanvas;

internal readonly record struct StatusSnapshot(InputStatus Input, NetworkStatus Network, SoundStatus? Sound,
    BatteryStatus? Battery)
{
    internal static StatusSnapshot Read(nint foreground, SoundStatus? sound) =>
        new(InputStatus.Read(foreground), NetworkStatus.Read(), sound, BatteryStatus.Read());
}

internal readonly record struct InputStatus(string Label, nint Ime, bool? IsOpen)
{
    internal static InputStatus Read(nint foreground)
    {
        uint thread = Native.GetWindowThreadProcessId(foreground, out _);
        if (foreground == 0 || thread == 0)
            return new("—", 0, null);
        int language = (int)(GetKeyboardLayout(thread).ToInt64() & 0xffff);
        if (language == 0)
            return new("—", 0, null);
        if ((language & 0x3ff) == 0x11) // LANG_JAPANESE
        {
            ThreadFocus info = new() { Size = Marshal.SizeOf<ThreadFocus>() };
            nint focus = GetGUIThreadInfo(thread, ref info) && info.Focus != 0 ? info.Focus : foreground;
            nint ime = ImmGetDefaultIMEWnd(focus);
            if (ime != 0 && QueryIme(ime, 5, 0, out nuint open) && open <= 1) // IMC_GETOPENSTATUS
                return new(open == 1 ? "あ" : "A", ime, open == 1);
            return new("日", 0, null);
        }
        try
        {
            string label = CultureInfo.GetCultureInfo(language).TwoLetterISOLanguageName.ToUpperInvariant();
            return new(label, 0, null);
        }
        catch (CultureNotFoundException)
        {
            return new("—", 0, null);
        }
    }

    internal void Toggle()
    {
        if (Ime != 0 && IsOpen is bool open)
            QueryIme(Ime, 6, open ? 0u : 1u, out _); // IMC_SETOPENSTATUS
    }

    private static bool QueryIme(nint ime, nuint command, nuint setting, out nuint result) =>
        SendMessageTimeout(ime, 0x0283, command, setting, 2, 35, out result) != 0; // WM_IME_CONTROL, SMTO_ABORTIFHUNG

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadFocus
    {
        internal int Size, Flags;
        internal nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal Native.Rect CaretArea;
    }

    [DllImport("user32.dll")] private static extern nint GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref ThreadFocus info);
    [DllImport("imm32.dll")] private static extern nint ImmGetDefaultIMEWnd(nint window);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendMessageTimeout(nint window, uint message, nuint wParam, nuint lParam,
        uint flags, uint timeout, out nuint result);
}

internal readonly record struct NetworkStatus(string Name, bool Connected, bool Wireless)
{
    internal static NetworkStatus Read()
    {
        try
        {
            NetworkInterface? active = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(adapter =>
                adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) &&
                adapter.GetIPProperties().GatewayAddresses.Count != 0);
            return active is null ? new("ネットワーク接続なし", false, false) :
                new(active.Name, true, active.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
        }
        catch (NetworkInformationException)
        {
            return new("接続状態を取得できません", false, false);
        }
    }
}

internal readonly record struct BatteryStatus(int? Percent, bool PluggedIn, bool Charging)
{
    internal static BatteryStatus? Read()
    {
        if (!GetSystemPowerStatus(out PowerState power) || power.BatteryFlags == 255 ||
            (power.BatteryFlags & 128) != 0)
            return null;
        int? percent = power.BatteryPercent <= 100 ? power.BatteryPercent : null;
        return new(percent, power.AC == 1, (power.BatteryFlags & 8) != 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerState
    {
        internal byte AC, BatteryFlags, BatteryPercent, SystemStatus;
        internal uint RemainingSeconds, FullSeconds;
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerState status);
}

internal readonly record struct SoundStatus(int Percent, bool Muted);

internal static class EndpointAudio
{
    internal static SoundStatus? Access(int? volume = null, bool toggleMute = false)
    {
        object? enumerator = null;
        IDevice? device = null;
        object? endpoint = null;
        try
        {
            enumerator = new DeviceEnumerator();
            ((IDeviceEnumerator)enumerator).GetDefaultAudioEndpoint(0, 1, out device); // eRender, eMultimedia
            Guid iid = typeof(IVolume).GUID;
            device.Activate(ref iid, 23, 0, out endpoint); // CLSCTX_ALL
            IVolume audio = (IVolume)endpoint;
            if (volume is int level)
                audio.SetMasterVolumeLevelScalar(level / 100f, Guid.Empty);
            audio.GetMute(out bool muted);
            if (toggleMute)
            {
                muted = !muted;
                audio.SetMute(muted, Guid.Empty);
            }
            audio.GetMasterVolumeLevelScalar(out float value);
            return new((int)MathF.Round(value * 100), muted);
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            if (endpoint is not null) Marshal.ReleaseComObject(endpoint);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class DeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        void EnumAudioEndpoints();
        void GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid id, uint context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVolume
    {
        void RegisterControlChangeNotify();
        void UnregisterControlChangeNotify();
        void GetChannelCount();
        void SetMasterVolumeLevel();
        void SetMasterVolumeLevelScalar(float level, in Guid context);
        void GetMasterVolumeLevel();
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel();
        void SetChannelVolumeLevelScalar();
        void GetChannelVolumeLevel();
        void GetChannelVolumeLevelScalar();
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, in Guid context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }
}
