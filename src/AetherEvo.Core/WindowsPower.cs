using System.Runtime.InteropServices;

namespace AetherEvo.Core;

/// <summary>
/// Windows 10/11 power awareness and Efficiency Mode (EcoQoS) control.
/// Lets background loops yield CPU frequency/cores when idle or on battery, then return to full speed instantaneously for active work.
/// </summary>
public static class WindowsPower
{
    const int ProcessPowerThrottling = 4;
    const uint ExecutionSpeed = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    struct PowerStatus
    {
        public byte AcLineStatus;      // 0 = offline (battery), 1 = online (AC), 255 = unknown
        public byte BatteryFlag;       // 128 = no system battery, 255 = unknown
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;  // 1 = Energy Saver / Battery Saver active
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus s);
    [DllImport("kernel32.dll")] static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool SetProcessInformation(nint process, int infoClass, ref PowerThrottlingState info, int size);

    static long _cachedAt;
    static int _packed; // bit 0 = OnBattery, bit 1 = EnergySaver, bits 8..15 = Percent+1 (0 = unknown)
    static volatile int _eco = -1; // -1 unset, 0 high-perf, 1 eco

    public static (bool OnBattery, bool EnergySaver, int Percent) Read(bool fresh = false)
    {
        if (!OperatingSystem.IsWindows()) return (false, false, -1);
        var now = Environment.TickCount64;
        var last = Volatile.Read(ref _cachedAt);
        if (!fresh && last != 0 && now - last < 5000) return Unpack(Volatile.Read(ref _packed));
        try
        {
            if (GetSystemPowerStatus(out var s))
            {
                var battery = s.AcLineStatus == 0 && (s.BatteryFlag & 128) == 0;
                var saver = s.SystemStatusFlag == 1;
                var pct = (s.BatteryFlag & 128) == 0 && s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : -1;
                var p = (battery ? 1 : 0) | (saver ? 2 : 0) | ((pct + 1) << 8);
                Volatile.Write(ref _packed, p);
                Volatile.Write(ref _cachedAt, now);
                return (battery, saver, pct);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return Unpack(Volatile.Read(ref _packed));
    }

    static (bool OnBattery, bool EnergySaver, int Percent) Unpack(int p) => ((p & 1) != 0, (p & 2) != 0, ((p >> 8) & 0xFF) - 1);

    public static bool OnBattery => Read().OnBattery;
    public static bool EnergySaver => Read().EnergySaver;

    /// <summary>Toggles Windows EcoQoS (Efficiency Mode) for the current process. No-op when state is unchanged or unsupported.</summary>
    public static void SetEcoQoS(bool enable)
    {
        if (!OperatingSystem.IsWindows()) return;
        var want = enable ? 1 : 0;
        if (Interlocked.Exchange(ref _eco, want) == want) return;
        try
        {
            var state = new PowerThrottlingState
            {
                Version = 1,
                ControlMask = ExecutionSpeed,
                StateMask = enable ? ExecutionSpeed : 0,
            };
            SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottlingState>());
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }
}
