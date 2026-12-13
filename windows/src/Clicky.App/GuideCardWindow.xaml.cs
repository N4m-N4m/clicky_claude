using System.Windows;
using System.Windows.Media;
using Clicky.Companion;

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
    public event Action? ExpandRequested;

    /// <summary>The user flagged the current step (wrong pointer, already done, not needed).</summary>
    public event Action<Clicky.Companion.GuideStepProblem>? StepFlagged;

    private void Flag_Click(object sender, RoutedEventArgs e)
    {
        if (FlagButton.ContextMenu is not { } menu) return;
        menu.PlacementTarget = FlagButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void FlagItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: string tag } &&
            Enum.TryParse<Clicky.Companion.GuideStepProblem>(tag, out var problem))
        {
            StepFlagged?.Invoke(problem);
            ShowStatus("Thanks, looking again…");
        }
    }

    /// <summary>The user muted (true) or unmuted (false) the spoken steps.</summary>
    public event Action<bool>? MuteToggled;

    private bool _muted;

    /// <summary>Shows the mute button in its state; null hides it (no voice set up).</summary>
    public void ShowVoice(bool? muted)
    {
        MuteButton.Visibility = muted is null ? Visibility.Collapsed : Visibility.Visible;
        _muted = muted ?? false;
        UpdateMuteButton();
    }

    // Segoe MDL2 Assets: Mute (speaker crossed out) and Volume.
    private static readonly string MutedGlyph = char.ConvertFromUtf32(0xE74F);
    private static readonly string SpeakerGlyph = char.ConvertFromUtf32(0xE767);

    private void UpdateMuteButton()
    {
        MuteIcon.Text = _muted ? MutedGlyph : SpeakerGlyph;
        MuteButton.ToolTip = _muted ? "Read the steps aloud" : "Stop reading the steps aloud";
        System.Windows.Automation.AutomationProperties.SetName(MuteButton, _muted ? "Unmute" : "Mute");
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        _muted = !_muted;
        UpdateMuteButton();
        MuteToggled?.Invoke(_muted);
    }
    public event Action? StopRequested;

    /// <summary>Design-time only.</summary>
    public GuideCardWindow() : this("export this document as a PDF")
    {
        ShowStep(2, 6, "Click Export in the left menu", "It's below Share, near the bottom.");
        ShowVoice(false);
        ShowStatus("Your turn");
        // WpfSnapshot --datacontext DesignData::GuideFinished renders the ended card with its rate row.
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue as string == "guide-finished") ShowFinished("Guide stopped.", success: false);
            if (e.NewValue as string == "guide-preparing")
            {
                StepText.Text = "Guide";
                ShowPreparing(AppMapper.Progress("InDesign", "Reading the controls of Poster1.indd",
                    "Checking whether InDesign has a scripting API before reading its menus.",
                    new[] { "Checking which apps are open", "Looking at your screen", "Searching the web for “InDesign UXP scripting”" },
                    TimeSpan.FromSeconds(48)));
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
        var controls = new FrameworkElement[] { FlagButton, MuteButton, ExpandButton, StopButton, SkipButton, Review, Grip, Header }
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
        FlagButton.Visibility = Visibility.Visible;
        InstructionText.Text = instruction;
        DetailText.Text = detail ?? "";
        DetailText.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        DoneList.Visibility = Visibility.Collapsed;
        KeepInPlace();
    }

    public void ShowStatus(string status) => StatusText.Text = status;

    /// <summary>
    /// Before the first step (mapping the app once): the main line says what is happening, the
    /// line under it what the agent is doing right now (and why, in its own words), then what it
    /// already did, so a wait of a minute or two reads as progress. The status shows the time
    /// it has taken so far. The text is <see cref="AppMapper.Progress"/>'s; a plain line works too.
    /// </summary>
    public void ShowPreparing(string text)
    {
        var view = PreparingView.Parse(text);
        InstructionText.Text = view.Title;
        DetailText.Text = view.Detail;
        DetailText.Visibility = view.Detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        DoneList.ItemsSource = view.Done;
        DoneList.Visibility = view.Done.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Text = view.Elapsed is { Length: > 0 } elapsed ? $"Preparing · {elapsed}" : "Preparing…";
        SkipButton.Visibility = Visibility.Collapsed; // nothing to skip before the first step
        FlagButton.Visibility = Visibility.Collapsed;
        KeepInPlace();
    }

    /// <summary>
    /// <see cref="ShowPreparing"/>'s text in parts: "Title: doing now", then lines starting with
    /// "why " (the agent's words), "done " (finished actions) and "time " (elapsed).
    /// </summary>
    internal sealed record PreparingView(string Title, string Detail, IReadOnlyList<string> Done, string? Elapsed)
    {
        public static PreparingView Parse(string text)
        {
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            var first = lines[0];
            var split = first.IndexOf(": ", StringComparison.Ordinal);
            var title = split < 0 ? first : first[..split];
            var now = split < 0 ? "" : first[(split + 2)..];
            string? why = null, elapsed = null;
            var done = new List<string>();
            foreach (var line in lines.Skip(1))
            {
                if (line.StartsWith("why ", StringComparison.Ordinal)) why = line[4..];
                else if (line.StartsWith("done ", StringComparison.Ordinal)) done.Add(line[5..]);
                else if (line.StartsWith("time ", StringComparison.Ordinal)) elapsed = line[5..];
            }
            var detail = why is { Length: > 0 } ? (now.Length > 0 ? now + Environment.NewLine + why : why) : now;
            return new PreparingView(title, detail, done, elapsed);
        }
    }

    public void ShowFinished(string message, bool success)
    {
        StepText.Text = success ? "Done" : "Guide ended";
        StepText.Foreground = success ? (Brush)FindResource("Success") : StepText.Foreground;
        StatusText.Text = "";
        InstructionText.Text = message;
        DetailText.Visibility = Visibility.Collapsed;
        DoneList.Visibility = Visibility.Collapsed;
        SkipButton.Visibility = Visibility.Collapsed;
        FlagButton.Visibility = Visibility.Collapsed;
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
    private void Expand_Click(object sender, RoutedEventArgs e) => ExpandRequested?.Invoke();
    private void Stop_Click(object sender, RoutedEventArgs e) => StopRequested?.Invoke();
}
