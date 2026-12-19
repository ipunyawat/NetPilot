using System.Runtime.InteropServices;

namespace NetPilot.Native;

/// <summary>Battery and display state, and Windows' efficiency mode for this process.</summary>
public static unsafe class Power
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus { public byte AcLine, BatteryFlag, BatteryPercent, SaverOn; public uint LifeTime, FullLifeTime; }
    [DllImport("kernel32.dll")] private static extern int GetSystemPowerStatus(out SystemPowerStatus s);

    [StructLayout(LayoutKind.Sequential)]
    private struct Throttling { public uint Version, ControlMask, StateMask; }
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern int SetProcessInformation(IntPtr process, int kind, in Throttling info, int size);

    private delegate uint PowerCallback(IntPtr ctx, uint type, byte* setting);
    [StructLayout(LayoutKind.Sequential)]
    private struct Subscription { public IntPtr Callback, Context; }
    [DllImport("powrprof.dll")] private static extern uint PowerSettingRegisterNotification(in Guid setting, uint flags, in Subscription s, out IntPtr h);
    private static readonly Guid DisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private static PowerCallback? _callback; // Windows keeps calling it for as long as the process lives

    private static volatile bool _displayOff;
    public static bool DisplayOff => _displayOff;
    public static bool OnBattery => GetSystemPowerStatus(out var s) != 0 && s.AcLine == 0;

    /// <summary>Keeps <see cref="DisplayOff"/> up to date. Without this, or if Windows refuses, it stays false.</summary>
    public static void WatchDisplay(Action turnedOn)
    {
        if (_callback is not null) return;
        _callback = (_, type, setting) =>
        {
            // POWERBROADCAST_SETTING: guid, data length u32, data (0 = off, 1 = on, 2 = dimmed)
            if (type != 0x8013 || setting == null) return 0;
            var off = *(uint*)(setting + 20) == 0;
            var wasOff = _displayOff;
            _displayOff = off;
            if (wasOff && !off) turnedOn();
            return 0;
        };
        var s = new Subscription { Callback = Marshal.GetFunctionPointerForDelegate(_callback) };
        PowerSettingRegisterNotification(DisplayState, 2, s, out _); // 2 = callback
    }

    /// <summary>Efficiency mode: slower clock and efficient cores, and timers that may be batched with others.</summary>
    public static void SetEfficient(bool on)
    {
        const uint executionSpeed = 1, ignoreTimerResolution = 4;
        var t = new Throttling { Version = 1, ControlMask = on ? executionSpeed | ignoreTimerResolution : 0, StateMask = on ? executionSpeed | ignoreTimerResolution : 0 };
        SetProcessInformation(GetCurrentProcess(), 4, t, sizeof(Throttling)); // 4 = ProcessPowerThrottling; best effort
    }
}
