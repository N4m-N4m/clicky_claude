using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Clicky.App;
using Clicky.Companion;
using Xunit;

namespace Clicky.Tests;

/// <summary>The right-click report menu on a real (offscreen) window with Clicky's theme.</summary>
public class ReportServiceLiveTests
{
    // One STA thread with one themed Application for every test here: WPF allows a
    // single Application per process, and views look their styles up in it.
    private static readonly Lazy<Dispatcher> Ui = new(() =>
    {
        Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
            var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
                new Uri("/Clicky.App;component/Themes/Clicky.xaml", UriKind.Relative)));
            dispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        ready.Wait();
        return dispatcher!;
    });

    private static Task<T> OnSta<T>(Func<T> work) => Ui.Value.InvokeAsync(work).Task;

    private static Window ThemedWindow(UIElement content) => new()
    {
        Width = 360, Height = 200, Left = -10000, Top = -10000,
        ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
        Content = content,
    };
    [Fact]
    public async Task RightClick_OnASessionTurn_OffersToCopyItsQuestionAndReply()
    {
        var headers = await OnSta(() =>
        {
            var view = new SessionView();
            var window = ThemedWindow(view);
            window.Height = 400;
            window.Show();
            var session = new ChatSession { Id = "s1", Title = "t" };
            session.Turns.Add(new SessionTurn(DateTimeOffset.Now, SessionTurnMode.Ask, "what is this error?", "a missing runtime."));
            view.ShowSession(session, "Ctrl + Alt");
            window.UpdateLayout();

            var prompt = FindText(view, "what is this error?")!;
            var service = new ReportService(new IssueReportStore(Path.GetTempPath()),
                () => Array.Empty<KeyValuePair<string, string>>(), () => Array.Empty<SessionTurn>(), (_, _) => { });
            var menu = service.BuildMenu(window, prompt);
            var result = menu.Items.OfType<MenuItem>().Select(i => (string)i.Header).ToList();
            window.Close();
            return result;
        });

        Assert.Equal(new[] { "Copy question", "Copy reply", "Report a problem here…", "Request a change here…", "Open reports folder" }, headers);
    }

    private static TextBlock? FindText(DependencyObject root, string text)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock { Text: var t } block && t == text) return block;
            if (FindText(child, text) is { } found) return found;
        }
        return null;
    }

    [Fact]
    public async Task RightClick_OpensTheReportMenu_WithEditCommandsInAField()
    {
        var headers = await OnSta(() =>
        {
            var reply = new TextBox { Name = "ReplyText", IsReadOnly = true, Text = "the seams lean" };
            var window = ThemedWindow(new StackPanel { Children = { reply } });
            window.Show();
            var service = new ReportService(new IssueReportStore(Path.GetTempPath()),
                () => Array.Empty<KeyValuePair<string, string>>(), () => Array.Empty<SessionTurn>(), (_, _) => { });
            service.Install();

            var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
            {
                // Real input arrives as PreviewMouseUp tunnelling from the window down; WPF raises
                // PreviewMouseRightButtonUp on each element along the way, the window first.
                RoutedEvent = Mouse.PreviewMouseUpEvent,
                Source = reply,
            };
            reply.RaiseEvent(click);

            var menu = service.OpenMenu;
            var result = (click.Handled, menu?.Style is not null,
                menu?.Items.OfType<MenuItem>().Select(i => (string)i.Header).ToList() ?? new List<string>());
            if (menu is not null) menu.IsOpen = false;
            window.Close();
            return result;
        });

        Assert.True(headers.Handled, "right-click not handled");
        Assert.True(headers.Item2, "menu not themed"); // not the default light menu
        Assert.Equal(new[] { "Copy", "Select all", "Report a problem here…", "Request a change here…", "Open reports folder" }, headers.Item3);
    }

    [Fact]
    public async Task Context_NamesTheClickedControlAndItsView_AndOutlinesItInTheScreenshot()
    {
        var (chain, png, target) = await OnSta(() =>
        {
            var review = new TurnReview(); // a real Clicky view with named, ided controls
            var window = ThemedWindow(review);
            window.Show();
            window.UpdateLayout();
            // Right-click lands on the glyph inside the thumbs-down button.
            var bad = (System.Windows.Controls.Primitives.ToggleButton)review.FindName("BadButton");
            var glyph = (TextBlock)bad.Content;
            var chain = ReportCollector.Chain(glyph);
            var target = ReportCollector.Target(glyph);
            var png = ReportCollector.Screenshot(window, target);
            window.Close();
            return (chain, png, target?.Name);
        });

        Assert.Equal("BadButton", target);
        Assert.Equal("TextBlock", chain[0].Type);
        Assert.Contains(chain, e => e.Name == "BadButton" && e.AutomationId == "RateBad" && e.Text == "Rate bad");
        Assert.Contains(chain, e => e.Type == "TurnReview" && e.SourceFile == "windows/src/Clicky.App/TurnReview.xaml");
        Assert.Equal("Window", chain[^1].Type);

        Assert.NotNull(png);
        var frame = BitmapDecoder.Create(new MemoryStream(png!), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
        new FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgra32, null, 0)
            .CopyPixels(pixels, frame.PixelWidth * 4, 0);
        var red = 0;
        for (var i = 0; i < pixels.Length; i += 4)
            if (pixels[i + 2] > 230 && pixels[i + 1] < 90 && pixels[i] < 80 && pixels[i + 3] > 200) red++;
        Assert.True(red > 40, $"expected a red outline in the screenshot, found {red} red pixels");
    }

    [Fact]
    public async Task Screenshot_OfAShadowedCard_IsTheWholeWindow_NotShiftedByTheShadow()
    {
        var (corner, cardLeftEdge, cardRightEdge, rightMargin) = await OnSta(() =>
        {
            var w = new ReportWindow(IssueReportKind.Change, "Button “Close” in GuideCardWindow")
            { Left = -10000, Top = -10000, ShowActivated = false };
            w.Show();
            w.UpdateLayout();
            var png = ReportCollector.Screenshot(w, null)!;
            w.Close();

            var frame = BitmapDecoder.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
            new FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgra32, null, 0).CopyPixels(pixels, frame.PixelWidth * 4, 0);
            byte Alpha(int x, int y) => pixels[(y * frame.PixelWidth + x) * 4 + 3];
            // The glass card sits inside a 24 px shadow margin on both sides.
            var mid = frame.PixelHeight / 2;
            return (Alpha(1, 1), Alpha(30, mid), Alpha(frame.PixelWidth - 30, mid), Alpha(frame.PixelWidth - 6, mid));
        });

        Assert.True(corner < 40, "the shadow margin's corner should be (nearly) transparent");
        Assert.True(cardLeftEdge > 200, "the card's left edge should be in the picture");
        Assert.True(cardRightEdge > 200, "the card's right edge should be in the picture, not cropped");
        Assert.True(rightMargin < 160, "the right shadow margin should be see-through (a shifted render puts card there)");
    }
}