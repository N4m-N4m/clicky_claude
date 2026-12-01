using System.Windows;
using System.Windows.Input;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>
/// The small card a right-click report is written in. It only asks for the
/// user's words and the kind; <see cref="ReportService"/> gathers the rest.
/// </summary>
public partial class ReportWindow : Window
{
    /// <summary>Raised with the kind and the user's note when they save.</summary>
    public event Action<IssueReportKind, string>? Saved;

    /// <summary>Design-time only.</summary>
    public ReportWindow() : this(IssueReportKind.Problem, "Button “Send” in TurnReview, IslandWindow")
    {
    }

    public ReportWindow(IssueReportKind kind, string about)
    {
        InitializeComponent();
        AboutText.Text = "About: " + about;
        AboutText.ToolTip = about;
        (kind == IssueReportKind.Problem ? ProblemKind : ChangeKind).IsChecked = true;
        Loaded += (_, _) => NoteBox.Focus();
    }

    private IssueReportKind Kind => ChangeKind.IsChecked == true ? IssueReportKind.Change : IssueReportKind.Problem;

    /// <summary>Next to the cursor (where the right-click was), kept on that monitor.</summary>
    public void PlaceAtCursor()
    {
        var area = ClickyWindows.CursorWorkArea();
        var cursor = ClickyWindows.CursorPositionDip();
        const double height = 300; // about the card's height; it only keeps the card on screen
        Left = Math.Clamp(cursor.X + 12, area.Left + 8, Math.Max(area.Left + 8, area.Right - Width - 8));
        Top = Math.Clamp(cursor.Y + 12, area.Top + 8, Math.Max(area.Top + 8, area.Bottom - height - 8));
    }

    private void Kind_Changed(object sender, RoutedEventArgs e)
    {
        if (Placeholder is null) return; // during InitializeComponent
        Placeholder.Text = Kind == IssueReportKind.Problem ? "What's wrong here?" : "What should change?";
    }

    private void NoteBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        Placeholder.Visibility = NoteBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.IsEnabled = !string.IsNullOrWhiteSpace(NoteBox.Text);
    }

    private void NoteBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            Save();
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Save();
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Save()
    {
        if (string.IsNullOrWhiteSpace(NoteBox.Text)) return;
        Saved?.Invoke(Kind, NoteBox.Text.Trim());
        Close();
    }
}
