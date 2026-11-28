using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Clicky.App;

/// <summary>Win32 helpers shared by Clicky's floating windows.</summary>
internal static class ClickyWindows
{
    /// <summary>Leave the window out of every screenshot (Windows 10 2004+).</summary>
    public static void ExcludeFromCapture(Window window) =>
        SetWindowDisplayAffinity(Handle(window), WDA_EXCLUDEFROMCAPTURE);

    /// <summary>Clicks work but the window never takes focus from the app the user is in.</summary>
    public static void NeverActivate(Window window)
    {
        var hwnd = Handle(window);
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    /// <summary>Keeps a floating window out of Alt+Tab and the taskbar while it can still take focus.</summary>
    public static void ToolWindow(Window window)
    {
        var hwnd = Handle(window);
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW);
    }

    /// <summary>Set by the running app; offscreen design renders can't show Mica, so they keep the solid background.</summary>
    public static bool MicaEnabled { get; set; }

    /// <summary>
    /// Gives a normal window Windows 11's Mica backdrop and a dark title bar, so the
    /// app windows sit in the desktop like Settings or Explorer do. On Windows 10
    /// the call is ignored and the window's own background shows instead.
    /// </summary>
    public static void ApplyMica(Window window)
    {
        if (!MicaEnabled) return;
        var hwnd = Handle(window);
        var dark = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        var backdrop = DWMSBT_MAINWINDOW;
        if (DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int)) != 0)
            return; // older Windows: keep the solid background

        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
        if (HwndSource.FromHwnd(hwnd) is { CompositionTarget: { } target })
            target.BackgroundColor = System.Windows.Media.Colors.Transparent;
        window.Background = System.Windows.Media.Brushes.Transparent;
    }

    /// <summary>Mouse input passes through to the windows underneath (or stops doing so).</summary>
    public static void SetClickThrough(Window window, bool clickThrough)
    {
        var hwnd = Handle(window);
        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        style = clickThrough ? style | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE : style & ~(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);
        SetWindowLong(hwnd, GWL_EXSTYLE, style);
    }

    /// <summary>
    /// Takes keyboard focus even when opened from a global key (which Windows
    /// does not count as input to Clicky) by briefly sharing the foreground
    /// window's input state.
    /// </summary>
    public static void TakeForeground(Window window)
    {
        var hwnd = Handle(window);
        var foreground = GetForegroundWindow();
        if (foreground == hwnd) return;
        var foregroundThread = GetWindowThreadProcessId(foreground, IntPtr.Zero);
        var ownThread = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != ownThread && AttachThreadInput(ownThread, foregroundThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) AttachThreadInput(ownThread, foregroundThread, false);
        }
        window.Activate();
    }

    /// <summary>The work area of the monitor under the cursor, in that monitor's DIPs.</summary>
    public static Rect CursorWorkArea()
    {
        GetCursorPos(out var cursor);
        var monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(monitor, ref info);
        var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0;
        var w = info.rcWork;
        return new Rect(w.Left / scale, w.Top / scale, (w.Right - w.Left) / scale, (w.Bottom - w.Top) / scale);
    }

    /// <summary>The physical cursor position.</summary>
    public static System.Drawing.Point CursorPosition()
    {
        GetCursorPos(out var p);
        return new System.Drawing.Point(p.X, p.Y);
    }

    /// <summary>True when the physical desktop point is over one of this process's windows.</summary>
    public static bool IsOwnWindowAt(System.Drawing.Point point)
    {
        var hwnd = WindowFromPoint(new POINT { X = point.X, Y = point.Y });
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessIdWithPid(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    private static IntPtr Handle(Window window) => new WindowInteropHelper(window).EnsureHandle();

    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_MAINWINDOW = 2; // Mica

    [StructLayout(LayoutKind.Sequential)] private struct MARGINS { public int Left, Right, Top, Bottom; }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")] private static extern uint GetWindowThreadProcessIdWithPid(IntPtr hWnd, out uint processId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT p, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
}
