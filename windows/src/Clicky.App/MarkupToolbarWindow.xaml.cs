using System.Windows;
using System.Windows.Media;

namespace Clicky.App;

/// <summary>Markup mode's toolbar. Never takes focus and never appears in screenshots.</summary>
public partial class MarkupToolbarWindow : Window
{
    private static readonly Brush SelectedBrush = new SolidColorBrush(Color.FromRgb(0x38, 0x38, 0x3A));

    public event Action<MarkupTool>? ToolChosen;
    public event Action? UndoRequested;
    public event Action? ClearRequested;
    public event Action? CancelRequested;
    public event Action? DoneRequested;

    public MarkupToolbarWindow()
    {
        InitializeComponent();
        ShowTool(MarkupTool.Pen);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ClickyWindows.ExcludeFromCapture(this);
        ClickyWindows.NeverActivate(this);
    }

    /// <summary>Top centre of the monitor under the cursor.</summary>
    public void PlaceOnCursorMonitor()
    {
        var area = ClickyWindows.CursorWorkArea();
        UpdateLayout();
        var width = ActualWidth > 0 ? ActualWidth : 420;
        Left = area.Left + (area.Width - width) / 2;
        Top = area.Top + 8;
    }

    /// <summary>The selected tool is filled so the current mode is always visible.</summary>
    public void ShowTool(MarkupTool tool)
    {
        PenButton.Background = tool == MarkupTool.Pen ? SelectedBrush : Brushes.Transparent;
        BoxButton.Background = tool == MarkupTool.Box ? SelectedBrush : Brushes.Transparent;
    }

    private void Pen_Click(object sender, RoutedEventArgs e) => ToolChosen?.Invoke(MarkupTool.Pen);
    private void Box_Click(object sender, RoutedEventArgs e) => ToolChosen?.Invoke(MarkupTool.Box);
    private void Undo_Click(object sender, RoutedEventArgs e) => UndoRequested?.Invoke();
    private void Clear_Click(object sender, RoutedEventArgs e) => ClearRequested?.Invoke();
    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();
    private void Done_Click(object sender, RoutedEventArgs e) => DoneRequested?.Invoke();
}
