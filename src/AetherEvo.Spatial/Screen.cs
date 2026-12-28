using AetherEvo.Shell.Interop;

namespace AetherEvo.Shell;

/// <summary>A monitor's working geometry in physical pixels, with its own scaling.</summary>
public sealed record Screen(int X, int Y, int W, int H, float Scale)
{
    static Screen From(nint m)
    {
        var i = new Native.MONITORINFO { Size = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(m, ref i) || i.Monitor.Width <= 0 || i.Monitor.Height <= 0) return new(0, 0, 1280, 720, 1f);
        if (Native.GetDpiForMonitor(m, 0, out var dpi, out _) != 0 || dpi == 0) dpi = 96;
        // Design units assume a 1080-line screen, so a 1440p or 4K display keeps the same composition.
        var scale = Math.Max(dpi / 96f, i.Monitor.Height / 1080f);
        return new(i.Monitor.Left, i.Monitor.Top, i.Monitor.Width, i.Monitor.Height, scale);
    }
    public static Screen Primary => From(Native.MonitorFromPoint(default, 1));
    /// <summary>Where the owner is working: the monitor holding the foreground window.</summary>
    public static Screen Active => From(Native.MonitorFromWindow(Native.GetForegroundWindow(), 1));
}
