using System.Windows;
using System.Windows.Media;

namespace Clicky.App;

/// <summary>
/// The step card shown while a guide runs: which step, what to do, and Skip /
/// Stop. It never takes focus (the user's input belongs to the app they are
/// learning) and never appears in screenshots.
/// </summary>
public partial class GuideCardWindow : Window, IReportState
{
    /// <summary>For right-click reports: the guide's goal, step and status as shown.</summary>
    public IEnumerable<KeyValuePair<string, string>> ReportState()
    {
        yield return new("Guide goal", GoalText.Text);
        yield return new("Guide card", StepText.Text + (StatusText.Text is { Length: > 0 } s ? " · " + s : ""));
        yield return new("Instruction shown", InstructionText.Text);
        if (DetailText.Visibility == Visibility.Visible) yield return new("Detail shown", DetailText.Text);
    }

    public event Action? SkipRequested;
    public event Action? StopRequested;

    /// <summary>Design-time only.</summary>
    public GuideCardWindow() : this("export this document as a PDF")
    {
        ShowStep(2, 6, "Click Export in the left menu", "It's below Share, near the bottom.");
        ShowStatus("Your turn");
        // WpfSnapshot --datacontext DesignData::GuideFinished renders the ended card with its rate row.
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue as string == "guide-finished") ShowFinished("Guide stopped.", success: false);
            if (e.NewValue as string == "guide-preparing")
            {
                StepText.Text = "Guide";
                ShowPreparing("Getting to know InDesign first: Reading the controls of Poster1.indd");
            }
        };
    }

    public GuideCardWindow(string goal)
    {
        InitializeComponent();
        GoalText.Text = goal;
        Grip.Cursor = System.Windows.Input.Cursors.SizeAll;
        Grip.MouseLeftButtonDown += (_, e) => BeginMove(e);
        Header.MouseLeftButtonDown += (_, e) => BeginMove(e);
    }

    /// <summary>Where the user last dragged a card to (DIPs), reused by the next guide in this run.</summary>
    private static Point? s_userPlace;

    private void BeginMove(System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState != System.Windows.Input.MouseButtonState.Pressed) return;
        try { DragMove(); } catch (InvalidOperationException) { return; }
        s_userPlace = new Point(Left, Top);
        e.Handled = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ClickyWindows.ExcludeFromCapture(this);
        ClickyWindows.NeverActivate(this);
        // Clicks go through the card except on its buttons: the user is working in the
        // app underneath, and the card must never be in the way of a step.
        ClickyWindows.SetPassThrough(this, true);
        _pointerWatch.Tick += (_, _) => FollowPointer();
        _pointerWatch.Start();
        Closed += (_, _) => _pointerWatch.Stop();
    }

    // ===== Staying out of the way =====

    /// <summary>Reads the pointer only (like the cursor's poll); nothing animates at rest.</summary>
    private readonly System.Windows.Threading.DispatcherTimer _pointerWatch = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private bool _passThrough = true;
    private bool _ghosted;
    private Rect _area;

    /// <summary>How see-through the card gets while the pointer is over its text.</summary>
    internal const double GhostOpacity = 0.25;

    /// <summary>A step target this close to the card (DIPs) sends the card to the other corner.</summary>
    internal const double DodgeMargin = 48;

    /// <summary>
    /// What the card does with the pointer at <paramref name="pointer"/> (window DIPs):
    /// over a control → catch the click; over the rest of the card → let it through and
    /// fade so the app shows; elsewhere → let it through, fully visible. While the user
    /// types a comment the card stays solid.
    /// </summary>
    internal static (bool PassThrough, bool Ghost) Decide(Point pointer, Rect card, IEnumerable<Rect> controls, bool typing)
    {
        if (controls.Any(c => c.Contains(pointer))) return (false, false);
        if (typing) return (true, false);
        return (true, card.Contains(pointer));
    }

    /// <summary>True when a step's target is under (or right next to) the card.</summary>
    internal static bool ShouldDodge(Point target, Rect card)
    {
        var zone = card;
        zone.Inflate(DodgeMargin, DodgeMargin);
        return zone.Contains(target);
    }

    private void FollowPointer()
    {
        if (!IsVisible || PresentationSource.FromVisual(this) is null) return;
        var physical = ClickyWindows.CursorPosition();
        var pointer = PointFromScreen(new Point(physical.X, physical.Y));
        var controls = new FrameworkElement[] { StopButton, SkipButton, Review, Grip, Header }
            .Where(c => c.IsVisible)
            .Select(BoundsOf);
        var typing = Review.IsVisible && Review.IsKeyboardFocusWithin;
        var (passThrough, ghost) = Decide(pointer, BoundsOf(Card), controls, typing);

        if (passThrough != _passThrough)
        {
            _passThrough = passThrough;
            ClickyWindows.SetPassThrough(this, passThrough);
        }
        if (ghost != _ghosted)
        {
            _ghosted = ghost;
            FadeTo(ghost ? GhostOpacity : 1.0);
        }
    }

    private Rect BoundsOf(FrameworkElement element) =>
        element.TransformToAncestor(this).TransformBounds(new Rect(element.RenderSize));

    private void FadeTo(double opacity)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            Card.BeginAnimation(OpacityProperty, null);
            Card.Opacity = opacity;
            return;
        }
        Card.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(opacity, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase(),
        });
    }

    /// <summary>
    /// The step points at <paramref name="physical"/> (desktop pixels): when that is under the
    /// card, move the card to the other half of the screen (top ↔ bottom), keeping its
    /// left-right place, so the target stays visible.
    /// </summary>
    public void AvoidPoint(Point physical)
    {
        if (PresentationSource.FromVisual(this) is null || _area.Width <= 0) return;
        if (!ShouldDodge(PointFromScreen(physical), BoundsOf(Card))) return;
        Top = InTopHalf ? _area.Bottom - ActualHeight - EdgeGap : _area.Top + EdgeGap;
    }

    private const double EdgeGap = 8;

    /// <summary>True when the card sits in the upper half of its monitor: it then grows downward.</summary>
    private bool InTopHalf => _area.Height <= 0 || Top + ActualHeight / 2 < _area.Top + _area.Height / 2;

    /// <summary>Top middle of the monitor under the cursor, or where the user last dragged a card to.</summary>
    public void PlaceOnCursorMonitor()
    {
        _area = ClickyWindows.CursorWorkArea();
        UpdateLayout();
        var place = TopMiddle(_area, Width);
        if (s_userPlace is { } user && _area.Contains(new Point(user.X + Width / 2, user.Y + 20)))
            place = user; // only when it is on this monitor
        Left = place.X;
        Top = place.Y;
    }

    /// <summary>Where a new card goes: centred at the top of the work area. Pure, for tests.</summary>
    internal static Point TopMiddle(Rect area, double width) =>
        new(area.Left + Math.Round((area.Width - width) / 2), area.Top + EdgeGap);

    public void ShowStep(int number, int total, string instruction, string? detail)
    {
        // The plan is known up front, so the card says how far along the user is.
        StepText.Text = total > 1 ? $"Step {number} of {total}" : $"Step {number}";
        SkipButton.Visibility = Visibility.Visible;
        InstructionText.Text = instruction;
        DetailText.Text = detail ?? "";
        DetailText.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        KeepInPlace();
    }

    public void ShowStatus(string status) => StatusText.Text = status;

    /// <summary>
    /// Before the first step (mapping the app once): the main line says what is happening and
    /// the line under it what the agent is doing right now, so a wait of a minute or two reads as progress.
    /// </summary>
    public void ShowPreparing(string text)
    {
        var split = text.IndexOf(": ", StringComparison.Ordinal);
        InstructionText.Text = split < 0 ? text : text[..split];
        DetailText.Text = split < 0 ? "" : text[(split + 2)..];
        DetailText.Visibility = split < 0 ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Text = "Preparing…";
        SkipButton.Visibility = Visibility.Collapsed; // nothing to skip before the first step
        KeepInPlace();
    }

    public void ShowFinished(string message, bool success)
    {
        StepText.Text = success ? "Done" : "Guide ended";
        StepText.Foreground = success ? (Brush)FindResource("Success") : StepText.Foreground;
        StatusText.Text = "";
        InstructionText.Text = message;
        DetailText.Visibility = Visibility.Collapsed;
        SkipButton.Visibility = Visibility.Collapsed;
        StopButton.Content = "Close";
        // The guide no longer needs the user's input elsewhere, so the card may take
        // focus: the rate row's comment box needs the keyboard.
        ClickyWindows.AllowActivate(this);
        Review.Visibility = Visibility.Visible;
        KeepInPlace();
    }

    /// <summary>The user rated the finished guide (and later sent a comment).</summary>
    public event Action<Clicky.Companion.TurnRating, string?>? Reviewed;

    private void Review_Submitted(object? sender, TurnReviewEventArgs e)
    {
        Reviewed?.Invoke(e.Rating, e.Feedback);
        if (e.Feedback is null) Activate(); // so the comment box can be typed in right away
        KeepInPlace();
    }

    // In the top half the card grows downward as its text changes; in the bottom half upward,
    // so it never runs off the screen edge it sits against.
    private void KeepInPlace()
    {
        if (!IsLoaded) return;
        if (InTopHalf) { UpdateLayout(); return; }
        var bottom = Top + ActualHeight;
        UpdateLayout();
        Top = bottom - ActualHeight;
    }

    private void Skip_Click(object sender, RoutedEventArgs e) => SkipRequested?.Invoke();
    private void Stop_Click(object sender, RoutedEventArgs e) => StopRequested?.Invoke();
}
