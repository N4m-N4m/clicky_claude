using System.Drawing;
using System.Windows.Threading;
using Clicky.App;
using Clicky.Capture;
using Xunit;
using Xunit.Abstractions;

namespace Clicky.Tests;

/// <summary>
/// Opens the real markup layer on the primary screen, draws a stroke, presses
/// Done and checks the stroke shows up in Clicky's own screen capture (that is
/// how the model sees the user's marks). Opt-in: CLICKY_LIVE_MARKUP=1 (the
/// screen dims for about a second).
/// </summary>
public class MarkupLiveTests
{
    private readonly ITestOutputHelper _output;
    public MarkupLiveTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// Regression: the drawing layer used to be raised above the toolbar (it takes
    /// focus for shortcuts, and again whenever it's drawn on), so its tint swallowed
    /// every click meant for Done, Clear, Undo and the rest.
    /// </summary>
    [Fact]
    public async Task Toolbar_StaysAboveTheDrawingLayer_WhenTheLayerIsActivated()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_LIVE_MARKUP") != "1") return;

        Dispatcher? ui = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            ui = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        ready.Wait();

        MarkupController? markup = null;
        try
        {
            var (toolbarAbove, ownerOk) = await ui!.InvokeAsync(() =>
            {
                var bounds = new Rectangle(0, 0,
                    (int)System.Windows.SystemParameters.PrimaryScreenWidth,
                    (int)System.Windows.SystemParameters.PrimaryScreenHeight);
                markup = new MarkupController(() => new[] { (bounds, 1.0, 1.0) });
                markup.Begin();
                var (toolbar, layer) = markup.WindowsForTest;
                // Drawing activates the layer again; that must not cover the toolbar.
                layer!.Activate();
                var toolbarHwnd = new System.Windows.Interop.WindowInteropHelper(toolbar!).Handle;
                var layerHwnd = new System.Windows.Interop.WindowInteropHelper(layer).Handle;
                return (IsAbove(toolbarHwnd, layerHwnd), toolbar!.Owner == layer);
            });

            Assert.True(ownerOk, "toolbar is not owned by the drawing layer");
            Assert.True(toolbarAbove, "toolbar is below the drawing layer, so its buttons can't be clicked");
        }
        finally
        {
            await ui!.InvokeAsync(() => markup?.Clear());
            ui.InvokeShutdown();
        }
    }

    /// <summary>True when <paramref name="upper"/> comes before <paramref name="lower"/> walking down the z-order.</summary>
    private static bool IsAbove(IntPtr upper, IntPtr lower)
    {
        for (var h = GetWindow(upper, GW_HWNDNEXT); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDNEXT))
            if (h == lower) return true;
        return false;
    }

    private const uint GW_HWNDNEXT = 2;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    [Fact]
    public async Task Marks_AppearInClickysScreenshot_AfterDone()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_LIVE_MARKUP") != "1") return;

        var before = await ScreenCapture.CaptureAllScreensAsJpegAsync(null, CancellationToken.None);
        var primary = before.First(s => s.DisplayBounds.X == 0 && s.DisplayBounds.Y == 0);

        Dispatcher? ui = null;
        MarkupController? markup = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            ui = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        ready.Wait();

        double scale = 1;
        Clicky.Companion.MarkupSummary? finished = null;
        await ui!.InvokeAsync(() =>
        {
            scale = primary.DisplayBounds.Width / System.Windows.SystemParameters.PrimaryScreenWidth;
            markup = new MarkupController(() => new[] { (primary.DisplayBounds, scale, scale) });
            markup.Finished += s => finished = s;
            markup.Begin();
            // A thick diagonal from (200,200) to (700,500) DIPs.
            markup.AddStrokeForTest(Enumerable.Range(0, 51).Select(i => new System.Windows.Point(200 + i * 10, 200 + i * 6)));
            markup.CompleteForTest();
        });

        try
        {
            Assert.NotNull(finished);
            Assert.Equal(1, finished!.StrokeCount);
            await Task.Delay(400); // let the compositor show the passive layer

            var after = await ScreenCapture.CaptureAllScreensAsJpegAsync(null, CancellationToken.None);
            var shot = after.First(s => s.DisplayBounds.X == 0 && s.DisplayBounds.Y == 0);
            using var bitmap = new Bitmap(new MemoryStream(shot.ImageBytes));
            var sx = (double)shot.ScreenshotPixelWidth / shot.DisplayBounds.Width;

            // Midpoint of the stroke: DIP (450, 350) -> physical -> screenshot pixels.
            int px = (int)Math.Round(450 * scale * sx), py = (int)Math.Round(350 * scale * sx);
            var red = 0;
            for (var dx = -3; dx <= 3; dx++)
            for (var dy = -3; dy <= 3; dy++)
            {
                var c = bitmap.GetPixel(px + dx, py + dy);
                if (c.R > 180 && c.G < 110 && c.B < 110) red++;
            }
            _output.WriteLine($"scale={scale} shot={shot.ScreenshotPixelWidth}x{shot.ScreenshotPixelHeight} probe=({px},{py}) redPixels={red}/49");
            Assert.True(red >= 5, $"stroke not visible in capture (red pixels {red}/49)");
        }
        finally
        {
            await ui.InvokeAsync(() => markup?.Clear());
            ui.InvokeShutdown();
        }
    }
}
