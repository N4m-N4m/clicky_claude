using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using Clicky.Overlay;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace Clicky.App;

public enum MarkupTool { Pen, Box }

/// <summary>
/// One monitor's drawing layer for markup mode: pen strokes (InkCanvas) and
/// numbered selection boxes. Interactive while drawing; afterwards it turns
/// click-through but keeps the marks visible so they appear in Clicky's
/// screenshot.
/// </summary>
internal sealed class MarkupWindow : Window
{
    public static readonly Color MarkColor = Color.FromRgb(0xFF, 0x3B, 0x30);
    private static readonly Brush DrawingTint = new SolidColorBrush(Color.FromArgb(0x14, 0, 0, 0));
    private static readonly Brush PassiveBackground = Brushes.Transparent;

    private readonly MarkupController _owner;
    private readonly InkCanvas _ink;
    private readonly Canvas _boxes;
    private Point? _boxStart;
    private WpfRectangle? _boxShape;

    public MarkupWindow(MarkupController owner, System.Drawing.Rectangle monitorBounds, double dpiScaleX, double dpiScaleY)
    {
        _owner = owner;
        MonitorBounds = monitorBounds;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        Background = DrawingTint;
        var dips = DpiHelper.ToDips(monitorBounds, dpiScaleX, dpiScaleY);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = dips.X;
        Top = dips.Y;
        Width = dips.Width;
        Height = dips.Height;

        _ink = new InkCanvas
        {
            Background = Brushes.Transparent,
            DefaultDrawingAttributes = new DrawingAttributes
            {
                Color = MarkColor,
                Width = 4,
                Height = 4,
                FitToCurve = true,
                IgnorePressure = true,
            },
            Cursor = Cursors.Pen,
        };
        _ink.StrokeCollected += (_, e) => _owner.OnStrokeAdded(this, e.Stroke);
        _boxes = new Canvas { IsHitTestVisible = false };

        var root = new Grid();
        root.Children.Add(_ink);
        root.Children.Add(_boxes);
        Content = root;

        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        KeyDown += (_, e) => _owner.OnKey(e);
    }

    public System.Drawing.Rectangle MonitorBounds { get; }
    public int StrokeCount => _ink.Strokes.Count;

    public void SetTool(MarkupTool tool)
    {
        _ink.EditingMode = tool == MarkupTool.Pen ? InkCanvasEditingMode.Ink : InkCanvasEditingMode.None;
        _ink.IsHitTestVisible = tool == MarkupTool.Pen;
        Cursor = tool == MarkupTool.Box ? Cursors.Cross : Cursors.Pen;
    }

    /// <summary>After Done: no tint, clicks pass through, marks stay.</summary>
    public void SetPassive()
    {
        Background = PassiveBackground;
        _ink.EditingMode = InkCanvasEditingMode.None;
        IsHitTestVisible = false;
        ClickyWindows.SetClickThrough(this, true);
    }

    public void RemoveStroke(Stroke stroke) => _ink.Strokes.Remove(stroke);

    internal void AddStroke(Stroke stroke) => _ink.Strokes.Add(stroke);

    public void RemoveBox(UIElement shape, UIElement badge)
    {
        _boxes.Children.Remove(shape);
        _boxes.Children.Remove(badge);
    }

    public void ClearMarks()
    {
        _ink.Strokes.Clear();
        _boxes.Children.Clear();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_owner.Tool != MarkupTool.Box) return;
        _boxStart = e.GetPosition(this);
        _boxShape = new WpfRectangle
        {
            Stroke = new SolidColorBrush(MarkColor),
            StrokeThickness = 2.5,
            Fill = new SolidColorBrush(Color.FromArgb(0x1A, MarkColor.R, MarkColor.G, MarkColor.B)),
            RadiusX = 3,
            RadiusY = 3,
        };
        Canvas.SetLeft(_boxShape, _boxStart.Value.X);
        Canvas.SetTop(_boxShape, _boxStart.Value.Y);
        _boxes.Children.Add(_boxShape);
        CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_boxStart is not { } start || _boxShape is null) return;
        var p = e.GetPosition(this);
        Canvas.SetLeft(_boxShape, Math.Min(start.X, p.X));
        Canvas.SetTop(_boxShape, Math.Min(start.Y, p.Y));
        _boxShape.Width = Math.Abs(p.X - start.X);
        _boxShape.Height = Math.Abs(p.Y - start.Y);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_boxStart is null || _boxShape is null) return;
        ReleaseMouseCapture();
        var shape = _boxShape;
        _boxStart = null;
        _boxShape = null;

        // A click without a drag is not a selection.
        if (shape.Width < 8 || shape.Height < 8)
        {
            _boxes.Children.Remove(shape);
            return;
        }

        var left = Canvas.GetLeft(shape);
        var top = Canvas.GetTop(shape);
        var topLeft = PointToScreen(new Point(left, top));
        var bottomRight = PointToScreen(new Point(left + shape.Width, top + shape.Height));
        var physical = System.Drawing.Rectangle.FromLTRB(
            (int)Math.Round(topLeft.X), (int)Math.Round(topLeft.Y),
            (int)Math.Round(bottomRight.X), (int)Math.Round(bottomRight.Y));

        var number = _owner.OnBoxAdded(this, shape, physical, out var badgeHolder);
        var badge = new Border
        {
            Background = new SolidColorBrush(MarkColor),
            CornerRadius = new CornerRadius(9),
            MinWidth = 18,
            Height = 18,
            Padding = new Thickness(5, 0, 5, 0),
            Child = new TextBlock
            {
                Text = number.ToString(),
                Foreground = Brushes.White,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Canvas.SetLeft(badge, left - 9);
        Canvas.SetTop(badge, top - 9);
        _boxes.Children.Add(badge);
        badgeHolder(badge);
    }
}
