using System.Diagnostics;
using Clicky.App;
using Xunit;
using Xunit.Abstractions;

namespace Clicky.Tests;

/// <summary>
/// Reads a real running app through UI Automation (read-only: no clicks, no keys).
/// Opt-in: set CLICKY_LIVE_UIA to a process name, e.g. InDesign.
/// </summary>
public class AppStateProbeLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Snapshot_ReadsTheRunningAppsTitleAndOpenWindows()
    {
        var name = Environment.GetEnvironmentVariable("CLICKY_LIVE_UIA");
        if (string.IsNullOrEmpty(name)) return;

        var process = Process.GetProcessesByName(name).FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero);
        Assert.NotNull(process);
        var window = new AppWindow(process!.MainWindowHandle, process.Id, process.ProcessName, process.MainWindowTitle);

        var sw = Stopwatch.StartNew();
        var snapshot = await AppStateProbe.SnapshotAsync(window);
        output.WriteLine($"[LIVE] {sw.ElapsedMilliseconds} ms\n{snapshot}");

        var rect = new System.Drawing.Rectangle();
        GetWindowRect(window.Handle, ref rect); // left, top, right, bottom
        var described = await AppStateProbe.DescribeAtAsync(new System.Drawing.Point(rect.X + 60, rect.Y + 12));
        output.WriteLine($"[LIVE] near the top left of the window: {described ?? "(nothing named)"}");

        Assert.NotNull(snapshot);
        Assert.Contains(process.ProcessName, snapshot);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, ref System.Drawing.Rectangle rect);
}
