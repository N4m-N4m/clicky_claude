using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>
/// Markup mode: the user draws (pen) and selects areas (numbered boxes) on
/// any monitor, then presses Done. The marks stay on screen, click-through,
/// so they appear in the screenshot sent with the next question, until
/// <see cref="Clear"/>.
/// </summary>
internal sealed class MarkupController
{
    private readonly Func<IReadOnlyList<(System.Drawing.Rectangle Bounds, double ScaleX, double ScaleY)>> _monitors;
    private readonly List<MarkupWindow> _windows = new();
    private readonly List<(MarkupWindow Window, System.Drawing.Rectangle Physical, UIElement Shape, UIElement? Badge)> _boxes = new();
    private readonly Stack<Action> _undo = new();
    private MarkupToolbarWindow? _toolbar;

    public MarkupController(Func<IReadOnlyList<(System.Drawing.Rectangle Bounds, double ScaleX, double ScaleY)>> monitors)
    {
        _monitors = monitors;
    }

    public MarkupTool Tool { get; private set; } = MarkupTool.Pen;

    /// <summary>True while the user is drawing.</summary>
    public bool IsDrawing { get; private set; }

    /// <summary>What is marked right now (also after Done).</summary>
    public MarkupSummary Summary => new(
        _windows.Sum(w => w.StrokeCount),
        _boxes.Select(b => b.Physical).ToList());

    /// <summary>Done: the marks stay. Argument is what was marked.</summary>
    public event Action<MarkupSummary>? Finished;

    /// <summary>Cancelled (Esc): nothing kept.</summary>
    public event Action? Cancelled;

    public void Begin()
    {
        Clear();
        IsDrawing = true;
        foreach (var (bounds, sx, sy) in _monitors())
        {
            var window = new MarkupWindow(this, bounds, sx, sy);
            window.SetTool(Tool);
            window.Show();
            _windows.Add(window);
        }

        // Keyboard shortcuts go to the layer under the cursor.
        var cursor = ClickyWindows.CursorPosition();
        var focus = _windows.FirstOrDefault(w => w.MonitorBounds.Contains(cursor)) ?? _windows.FirstOrDefault();

        // The toolbar is owned by that layer: Windows keeps an owned window above its
        // owner, so activating the layer (for keys, or by drawing on it) can never
        // cover the toolbar and swallow clicks meant for its buttons.
        _toolbar = new MarkupToolbarWindow { Owner = focus };
        _toolbar.ToolChosen += SetTool;
        _toolbar.UndoRequested += Undo;
        _toolbar.ClearRequested += ClearMarks;
        _toolbar.CancelRequested += Cancel;
        _toolbar.DoneRequested += Done;
        _toolbar.Show();
        _toolbar.PlaceOnCursorMonitor();
        _toolbar.ShowTool(Tool);

        if (focus is not null) ClickyWindows.TakeForeground(focus);
        DebugLog.Write($"[MARKUP] begin monitors={_windows.Count}");
    }

    public void SetTool(MarkupTool tool)
    {
        Tool = tool;
        foreach (var w in _windows) w.SetTool(tool);
        _toolbar?.ShowTool(tool);
    }

    internal void OnStrokeAdded(MarkupWindow window, Stroke stroke) =>
        _undo.Push(() => window.RemoveStroke(stroke));

    /// <summary>Registers a finished box; returns its number (1-based across all monitors).</summary>
    internal int OnBoxAdded(MarkupWindow window, UIElement shape, System.Drawing.Rectangle physical, out Action<UIElement> setBadge)
    {
        _boxes.Add((window, physical, shape, null));
        var index = _boxes.Count - 1;
        setBadge = badge =>
        {
            _boxes[index] = _boxes[index] with { Badge = badge };
        };
        _undo.Push(() =>
        {
            var entry = _boxes[index];
            window.RemoveBox(entry.Shape, entry.Badge!);
            _boxes.RemoveAt(index);
        });
        return _boxes.Count;
    }

    internal void OnKey(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Cancel(); break;
            case Key.Enter: Done(); break;
            case Key.P: SetTool(MarkupTool.Pen); break;
            case Key.B: SetTool(MarkupTool.Box); break;
            case Key.Z when (Keyboard.Modifiers & ModifierKeys.Control) != 0: Undo(); break;
            default: return;
        }
        e.Handled = true;
    }

    public void Undo()
    {
        if (_undo.Count > 0) _undo.Pop()();
    }

    private void ClearMarks()
    {
        foreach (var w in _windows) w.ClearMarks();
        _boxes.Clear();
        _undo.Clear();
    }

    /// <summary>Test hook: a stroke through these DIP points on the first monitor's layer.</summary>
    internal void AddStrokeForTest(IEnumerable<System.Windows.Point> points) =>
        _windows[0].AddStroke(new Stroke(new StylusPointCollection(points.Select(p => new StylusPoint(p.X, p.Y))))
        {
            DrawingAttributes = new DrawingAttributes { Color = MarkupWindow.MarkColor, Width = 4, Height = 4 },
        });

    /// <summary>Test hook: the toolbar and the first drawing layer, for z-order checks.</summary>
    internal (Window? Toolbar, Window? Layer) WindowsForTest => (_toolbar, _windows.FirstOrDefault());

    /// <summary>Same as the toolbar's Done.</summary>
    internal void CompleteForTest() => Done();

    private void Done()
    {
        if (!IsDrawing) return;
        IsDrawing = false;
        CloseToolbar();
        var summary = Summary;
        if (summary.IsEmpty)
        {
            Clear();
            Cancelled?.Invoke();
            return;
        }
        foreach (var w in _windows) w.SetPassive();
        DebugLog.Write($"[MARKUP] done {summary.Describe()}");
        Finished?.Invoke(summary);
    }

    private void Cancel()
    {
        Clear();
        Cancelled?.Invoke();
    }

    /// <summary>Removes all marks and windows.</summary>
    public void Clear()
    {
        IsDrawing = false;
        CloseToolbar();
        foreach (var w in _windows) w.Close();
        _windows.Clear();
        _boxes.Clear();
        _undo.Clear();
    }

    private void CloseToolbar()
    {
        _toolbar?.Close();
        _toolbar = null;
    }
}
