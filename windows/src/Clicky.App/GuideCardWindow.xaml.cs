using System.Windows;
using System.Windows.Media;

namespace Clicky.App;

/// <summary>
/// The step card shown while a guide runs: which step, what to do, and Skip /
/// Stop. It never takes focus (the user's input belongs to the app they are
/// learning) and never appears in screenshots.
/// </summary>
public partial class GuideCardWindow : Window
{
    public event Action? SkipRequested;
    public event Action? StopRequested;

    /// <summary>Design-time only.</summary>
    public GuideCardWindow() : this("export this document as a PDF")
    {
        ShowStep(2, "Click Export in the left menu", "It's below Share, near the bottom.");
        ShowStatus("Your turn");
    }

    public GuideCardWindow(string goal)
    {
        InitializeComponent();
        GoalText.Text = goal;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ClickyWindows.ExcludeFromCapture(this);
        ClickyWindows.NeverActivate(this);
    }

    /// <summary>Bottom-right of the monitor under the cursor, clear of menus at the top.</summary>
    public void PlaceOnCursorMonitor()
    {
        var area = ClickyWindows.CursorWorkArea();
        UpdateLayout();
        Left = area.Right - Width - 8;
        Top = area.Bottom - (ActualHeight > 0 ? ActualHeight : 200) - 8;
    }

    public void ShowStep(int number, string instruction, string? detail)
    {
        StepText.Text = $"STEP {number}";
        InstructionText.Text = instruction;
        DetailText.Text = detail ?? "";
        DetailText.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        KeepInPlace();
    }

    public void ShowStatus(string status) => StatusText.Text = status;

    public void ShowFinished(string message, bool success)
    {
        StepText.Text = success ? "DONE" : "GUIDE ENDED";
        StepText.Foreground = success ? (Brush)FindResource("Success") : StepText.Foreground;
        StatusText.Text = "";
        InstructionText.Text = message;
        DetailText.Visibility = Visibility.Collapsed;
        SkipButton.Visibility = Visibility.Collapsed;
        StopButton.Content = "Close";
        KeepInPlace();
    }

    // The card grows upward from the bottom edge as its text changes.
    private void KeepInPlace()
    {
        if (!IsLoaded) return;
        var bottom = Top + ActualHeight;
        UpdateLayout();
        Top = bottom - ActualHeight;
    }

    private void Skip_Click(object sender, RoutedEventArgs e) => SkipRequested?.Invoke();
    private void Stop_Click(object sender, RoutedEventArgs e) => StopRequested?.Invoke();
}
