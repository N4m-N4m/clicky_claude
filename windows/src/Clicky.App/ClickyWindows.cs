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

    /// <summary>Leave a popup (a context menu's own window) out of every screenshot.</summary>
    public static void ExcludeFromCapture(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
    }

    /// <summary>
    /// Every Clicky window and context menu stays out of screenshots: the models look at the
    /// user's apps, and a report card or Clicky's own menu in the picture once became guide
    /// steps ("click Cancel to close the report dialog"). Two windows are meant to be seen:
    /// the user's markup (what they drew is part of the question) and the pointing smoke
    /// fixture (its buttons are the targets). Call once at startup.
    /// </summary>
    public static void ExcludeAllFromCapture()
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window w and not MarkupWindow and not PointingSmokeWindow) ExcludeFromCapture(w);
            }));
        EventManager.RegisterClassHandler(typeof(System.Windows.Controls.ContextMenu),
            System.Windows.Controls.ContextMenu.OpenedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is System.Windows.Controls.ContextMenu menu && PresentationSource.FromVisual(menu) is HwndSource source)
                    ExcludeFromCapture(source.Handle);
            }));
    }

    /// <summary>True when the window in front (the one taking keys) is one of Clicky's.</summary>
    public static bool IsOwnWindowInFront()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessIdWithPid(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    /// <summary>Clicks work but the window never takes focus from the app the user is in.</summary>
    public static void NeverActivate(Window window)
    {
        var hwnd = Handle(window);
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    /// <summary>Undoes <see cref="NeverActivate"/> (keeps it a tool window): for a card that now needs typing.</summary>
    public static void AllowActivate(Window window)
    {
        var hwnd = Handle(window);
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) & ~WS_EX_NOACTIVATE);
    }

    /// <summary>Keeps a floating window out of Alt+Tab and the taskbar while it can still take focus.</summary>
    public static void ToolWindow(Window window)
    {
        var hwnd = Handle(window);
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW);
    }

    /// <summary>
    /// Gives a floating tool window a taskbar button (and Alt+Tab entry) while it acts
    /// as a normal window, and takes it away again when it goes back to floating.
    /// </summary>
    public static void SetTaskbarButton(Window window, bool show)
    {
        if (window.ShowInTaskbar != show) window.ShowInTaskbar = show;
        var hwnd = Handle(window);
        if (hwnd == IntPtr.Zero) return;
        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        var wanted = show
            ? (style & ~WS_EX_TOOLWINDOW) | WS_EX_APPWINDOW
            : (style | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
        if (wanted != style) SetWindowLong(hwnd, GWL_EXSTYLE, wanted);
        if (!window.IsVisible) return;
        try
        {
            var taskbar = (ITaskbarList)new TaskbarList();
            taskbar.HrInit();
            if (show) taskbar.AddTab(hwnd); else taskbar.DeleteTab(hwnd);
        }
        catch (COMException) { }
    }

    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    private class TaskbarList { }

    [ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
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
    /// Mouse input passes through (or not), leaving the window's other styles alone:
    /// for a card that must stay non-activating while parts of it become clickable.
    /// </summary>
    public static void SetPassThrough(Window window, bool passThrough)
    {
        var hwnd = Handle(window);
        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        var updated = passThrough ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT;
        if (updated != style) SetWindowLong(hwnd, GWL_EXSTYLE, updated);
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

    /// <summary>The cursor in the DIPs of its monitor (the same space as <see cref="CursorWorkArea"/>).</summary>
    public static Point CursorPositionDip()
    {
        GetCursorPos(out var cursor);
        var monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0;
        return new Point(cursor.X / scale, cursor.Y / scale);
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

    /// <summary>
    /// "blender — scene.blend — Blender 5.3": the app the user was working in, i.e. the
    /// topmost normal window that isn't Clicky's (the island is in front while typing).
    /// </summary>
    public static string? WorkingApp() =>
        WorkingWindow() is { } w ? $"{w.Process} — {(w.Title.Length > 120 ? w.Title[..119] + "…" : w.Title)}" : null;

    /// <summary>The app window the user works in: the topmost visible, titled, unowned window that isn't Clicky's.</summary>
    public static AppWindow? WorkingWindow()
    {
        var self = (uint)Environment.ProcessId;
        AppWindow? found = null;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero ||
                (GetWindowLong(hwnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            GetWindowThreadProcessIdWithPid(hwnd, out var pid);
            if (pid == self) return true;
            var title = new System.Text.StringBuilder(256);
            if (GetWindowText(hwnd, title, title.Capacity) == 0) return true;
            string process;
            try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); process = p.ProcessName; }
            catch { process = "?"; }
            found = new AppWindow(hwnd, (int)pid, process, title.ToString().Trim());
            return false; // EnumWindows goes top to bottom: the first match is the one in front
        }, IntPtr.Zero);
        return found;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    private const uint GW_OWNER = 4;
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int max);

    private static IntPtr Handle(Window window) => new WindowInteropHelper(window).EnsureHandle();

    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_APPWINDOW = 0x40000;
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

/// <summary>An app's main window: its handle, process id and name ("InDesign"), and title.</summary>
internal sealed record AppWindow(IntPtr Handle, int ProcessId, string Process, string Title);
