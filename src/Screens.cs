using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Ironkeep;

/// <summary>Puts the window in the middle of the monitor you're using, small enough that no edge is ever cut off.</summary>
static class Screens
{
    const double Margin = 0.94;

    /// <summary>Where a window of the wanted size goes inside a monitor's usable area. All in real pixels.</summary>
    public static (int X, int Y, int W, int H) Place(int left, int top, int right, int bottom, double scale, double width, double height)
    {
        int areaW = right - left, areaH = bottom - top;
        var w = (int)Math.Min(width * scale, areaW * Margin);
        var h = (int)Math.Min(height * scale, areaH * Margin);
        return (left + (areaW - w) / 2, top + (areaH - h) / 2, w, h);
    }

    public static void Center(Window window, double width, double height, double minWidth, double minHeight)
    {
        var handle = new WindowInteropHelper(window).Handle;
        _ = GetCursorPos(out var mouse);
        var (area, scale) = Area(MonitorFromPoint(mouse, 2));
        // A small or zoomed-in monitor may have less room than the usual minimum.
        (window.MinWidth, window.MinHeight) = (Math.Min(minWidth, (area.Right - area.Left) / scale * Margin), Math.Min(minHeight, (area.Bottom - area.Top) / scale * Margin));
        var (x, y, w, h) = Place(area.Left, area.Top, area.Right, area.Bottom, scale, width, height);
        // Twice: moving to a monitor with another zoom level makes Windows resize the window on the way.
        for (var i = 0; i < 2; i++) _ = SetWindowPos(handle, IntPtr.Zero, x, y, w, h, 0x14);
        DebugReport.Placement = $"{w}x{h} at {x},{y}, monitor {area.Left},{area.Top} to {area.Right},{area.Bottom}, zoom {scale:P0}";
        Log.Write("window", DebugReport.Placement);
    }

    /// <summary>True when the title bar can't be reached, for example after a monitor was unplugged.</summary>
    public static bool Lost(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero || window.WindowState != WindowState.Normal || !GetWindowRect(handle, out var now)) return false;
        var (area, _) = Area(MonitorFromWindow(handle, 2));
        return now.Top < area.Top - 8 || now.Top > area.Bottom - 40 || now.Right < area.Left + 80 || now.Left > area.Right - 80;
    }

    static (Rectangle Area, double Scale) Area(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return (new() { Right = 1280, Bottom = 720 }, 1);
        return (info.Work, GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1);
    }

    [StructLayout(LayoutKind.Sequential)] struct Spot { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct Rectangle { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Rectangle Whole, Work; public uint Flags; }

    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool GetCursorPos(out Spot point);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern IntPtr MonitorFromPoint(Spot point, uint otherwise);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern IntPtr MonitorFromWindow(IntPtr window, uint otherwise);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool GetWindowRect(IntPtr window, out Rectangle area);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("shcore.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int GetDpiForMonitor(IntPtr monitor, int kind, out uint x, out uint y);
}
