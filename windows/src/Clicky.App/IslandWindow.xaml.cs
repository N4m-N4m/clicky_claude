using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>
/// Clicky's dynamic island: one glass surface at the top of the screen that
/// shows what Clicky is doing (listening, thinking, speaking, working on a
/// task, reply ready) as a compact pill, and expands into the prompt and
/// reply card (Ctrl+Alt+Space, tray "Ask…", or a click on the pill).
/// Nothing is on screen while Clicky is idle.
///
/// The window is excluded from screen capture, so it can stay open while
/// Clicky screenshots what is behind it.
/// </summary>
public partial class IslandWindow : Window
{
    private enum Shape { Hidden, Compact, Expanded }
    private enum Activity { None, Listening, Thinking, Speaking, Task, Done, Error }

    private const double CompactHeight = 36;
    private const double ExpandedRadius = 20;

    private CompanionViewModel _viewModel;
    private readonly bool _speechAvailable;

    // Geometry and presence, all sprung so a retarget mid-flight stays smooth.
    private readonly Spring _width = new(CompactHeight);
    private readonly Spring _height = new(CompactHeight);
    private readonly Spring _radius = new(CompactHeight / 2);
    private readonly Spring _presence = new(0, stiffness: 300, dampingRatio: 1, epsilon: 0.002);
    private readonly Spring _expandMix = new(0, stiffness: 340, dampingRatio: 1, epsilon: 0.002);

    private bool _expanded;
    private bool _showReply;
    private bool _showingTask;
    private bool _hidingForMarkup;
    private bool _alwaysSnap; // design-time renders have no frame clock
    private DateTime _peekUntil = DateTime.MinValue;
    private Shape _shape = Shape.Hidden;
    private Activity _activity = Activity.None;

    private bool _rendering;
    private TimeSpan _lastFrame;
    private double _clock;
    private double _smoothedLevel;
    private readonly Rectangle[] _bars;
    // Same frames and pace as the cursor's spinner (Clicky.Overlay.CompanionCursorControl).
    private static readonly string[] SparkFrames = { "·", "✢", "✳", "✶", "✻", "✽" };
    private const double SparkFrameSeconds = 0.12;
    private static readonly double[] BarProfile = { 0.55, 0.85, 1.0, 0.8, 0.6 };
    private static readonly double[] BarPhase = { 0.0, 1.7, 0.6, 2.4, 1.1 };

    /// <summary>Raised when the user asks a question: (text, speakReply).</summary>
    public event Action<string, bool>? PromptSubmitted;

    /// <summary>Raised when the user hands over a task (Do mode): the text, possibly "@agent ...".</summary>
    public event Action<string>? TaskSubmitted;

    /// <summary>Raised when the user starts a step-by-step guide: (goal, speak steps).</summary>
    public event Action<string, bool>? GuideSubmitted;

    /// <summary>The user wants to draw on / select parts of the screen.</summary>
    public event Action? DrawRequested;

    /// <summary>The user removed their marks, or closed the card (marks no longer needed).</summary>
    public event Action? MarksDiscarded;

    /// <summary>Saved agent names, shown in the Do placeholder and matched after "@".</summary>
    public IReadOnlyList<string> AgentNames { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Design-time only (WpfSnapshot): renders the DataContext without animation.
    /// A view model whose LlmModelDisplay is "compact" renders the pill; anything else the card.
    /// </summary>
    public IslandWindow() : this(new CompanionViewModel(), speechAvailable: true)
    {
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is not CompanionViewModel vm) return;
            _viewModel.PropertyChanged -= OnViewModelChanged;
            _viewModel = vm;
            _viewModel.PropertyChanged += OnViewModelChanged;
            var compact = vm.LlmModelDisplay == "compact";
            if (vm.IsAgentRunning)
            {
                AgentNames = new[] { "daily-brief", "desktop-operator", "research" };
                DoMode.IsChecked = true;
                _showingTask = true;
            }
            if (compact)
            {
                if (vm.VoiceState == VoiceState.Idle && !vm.IsAgentRunning)
                    _peekUntil = DateTime.MaxValue;
            }
            else
            {
                _expanded = true;
                _showReply = vm.LastPromptText is not null;
            }
            _alwaysSnap = true;
            UpdateStatus();
            // A mid-grey desktop stand-in, so the glass is judged against something.
            Stage.Background = new SolidColorBrush(Color.FromRgb(0x5A, 0x60, 0x6B));
            Height = compact ? 110 : vm.ResponseText?.Length > 600 ? 620 : 380;
            Loaded += (_, _) => Evaluate(snap: true);
        };
    }

    public IslandWindow(CompanionViewModel viewModel, bool speechAvailable)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        _bars = new[] { Bar0, Bar1, Bar2, Bar3, Bar4 };

        // Without a speech service there is nothing to toggle.
        _speechAvailable = speechAvailable;
        SpeakReplyCheck.Visibility = speechAvailable ? Visibility.Visible : Visibility.Collapsed;

        _viewModel.PropertyChanged += OnViewModelChanged;
        CompactLayer.SizeChanged += (_, _) => Retarget();
        ExpandedLayer.SizeChanged += (_, _) => Retarget();
        Island.MouseEnter += (_, _) => ExtendPeek(TimeSpan.FromSeconds(3));
        Deactivated += (_, _) => OnDeactivated();
        UpdateStatus();
    }

    private bool IsBusy => _viewModel.VoiceState is not VoiceState.Idle
        || (_showingTask && _viewModel.IsAgentRunning);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ClickyWindows.ExcludeFromCapture(this);
        ClickyWindows.ToolWindow(this);
    }

    // ===== Public surface (used by App) =====

    /// <summary>
    /// Opens the card. With <paramref name="activate"/> the input takes keyboard
    /// focus (the user is about to type); without it nothing steals focus and the
    /// island only shows progress, so a prompt sent by a script stays out of the way.
    /// </summary>
    public void ShowAtCursor(bool activate = true)
    {
        if (!activate)
        {
            Evaluate();
            return;
        }

        _expanded = true;
        Evaluate();
        ClickyWindows.TakeForeground(this);
        PromptInput.Focus();
        PromptInput.SelectAll();
    }

    /// <summary>Sends what is in the input box.</summary>
    public void Submit()
    {
        var text = PromptInput.Text.Trim();
        if (text.Length == 0) return;
        PromptInput.Clear();
        if (DoMode.IsChecked == true)
            SubmitTask(text);
        else if (GuideMode.IsChecked == true)
            GuideSubmitted?.Invoke(text, SpeakReplyCheck.IsChecked == true);
        else
            SubmitText(text, SpeakReplyCheck.IsChecked == true);
    }

    /// <summary>Hands a task to an agent (also used by the command pipe).</summary>
    public void SubmitTask(string text)
    {
        _showingTask = true;
        _showReply = true;
        TaskSubmitted?.Invoke(text.Trim());
        UpdateStatus();
        Evaluate();
    }

    /// <summary>Sends a prompt as if typed (also used by the command pipe).</summary>
    public void SubmitText(string text, bool speak)
    {
        _showingTask = false;
        _showReply = true;
        PromptSubmitted?.Invoke(text.Trim(), speak);
        UpdateStatus();
        Evaluate();
    }

    /// <summary>Hide at once while the user draws or a guide runs, without dropping anything.</summary>
    public void HideForMarkup()
    {
        _hidingForMarkup = true;
        _expanded = false;
        _presence.Snap();
        Hide();
        _shape = Shape.Hidden;
        _hidingForMarkup = false;
    }

    /// <summary>Shows "2 drawings, 1 box" (or nothing). Marks switch the card to Ask.</summary>
    public void SetMarks(MarkupSummary? marks)
    {
        var has = marks is { IsEmpty: false };
        MarksRow.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        MarksText.Text = has ? "Your marks: " + marks!.Describe() : "";
        if (has) AskMode.IsChecked = true;
    }

    /// <summary>Opens the card in Guide mode (voice "walk me through…" without a goal, tray).</summary>
    public void SelectGuideMode() => GuideMode.IsChecked = true;

    // ===== State =====

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CompanionViewModel.VoiceState):
            {
                // A finished turn the user didn't watch in the card leaves a short peek of the reply.
                var finished = _viewModel.VoiceState == VoiceState.Idle && _activity is Activity.Thinking or Activity.Speaking;
                if (finished && !_expanded) StartPeek();
                if (_viewModel.VoiceState != VoiceState.Idle) _peekUntil = DateTime.MinValue;
                break;
            }
            case nameof(CompanionViewModel.IsAgentRunning):
                if (!_viewModel.IsAgentRunning && _showingTask && !_expanded) StartPeek();
                break;
            case nameof(CompanionViewModel.InputLevel):
                return; // read every frame by the render loop
            case nameof(CompanionViewModel.ResponseText) or nameof(CompanionViewModel.LastError)
                when _expanded && _showReply:
                Dispatcher.InvokeAsync(() => ReplyScroll.ScrollToEnd());
                break;
        }

        Dispatcher.InvokeAsync(() =>
        {
            UpdateStatus();
            Evaluate();
        });
    }

    private void StartPeek()
    {
        var chars = (_viewModel.ResponseText ?? _viewModel.LastError ?? "").Length;
        _peekUntil = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Min(12, 6 + chars / 40.0));
        Dispatcher.InvokeAsync(SchedulePeekEnd);
    }

    private void ExtendPeek(TimeSpan by)
    {
        if (_peekUntil == DateTime.MinValue || _peekUntil == DateTime.MaxValue) return;
        var until = DateTime.UtcNow + by;
        if (until > _peekUntil) _peekUntil = until;
        SchedulePeekEnd();
    }

    private System.Windows.Threading.DispatcherTimer? _peekTimer;

    private void SchedulePeekEnd()
    {
        _peekTimer ??= new System.Windows.Threading.DispatcherTimer();
        _peekTimer.Stop();
        _peekTimer.Tick -= OnPeekTimer;
        _peekTimer.Tick += OnPeekTimer;
        var left = _peekUntil - DateTime.UtcNow;
        _peekTimer.Interval = left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1);
        _peekTimer.Start();
    }

    private void OnPeekTimer(object? sender, EventArgs e)
    {
        _peekTimer!.Stop();
        if (Island.IsMouseOver && DateTime.UtcNow >= _peekUntil)
        {
            ExtendPeek(TimeSpan.FromSeconds(2));
            return;
        }
        Evaluate();
    }

    private Activity CurrentActivity()
    {
        switch (_viewModel.VoiceState)
        {
            case VoiceState.Listening: return Activity.Listening;
            case VoiceState.Processing: return Activity.Thinking;
            case VoiceState.Responding: return Activity.Speaking;
        }
        if (_showingTask && _viewModel.IsAgentRunning) return Activity.Task;
        if (DateTime.UtcNow < _peekUntil) return _viewModel.HasError ? Activity.Error : Activity.Done;
        return Activity.None;
    }

    /// <summary>Decides what the island should be and starts moving there.</summary>
    private void Evaluate(bool snap = false)
    {
        _activity = CurrentActivity();
        _shape = _expanded ? Shape.Expanded : _activity != Activity.None ? Shape.Compact : Shape.Hidden;

        ReplyArea.Visibility = _showReply ? Visibility.Visible : Visibility.Collapsed;
        UpdateCompactContent();

        if (_shape != Shape.Hidden && !IsVisible)
        {
            PlaceOnCursorMonitor();
            // Grow out of a small pill at the top edge, like the island it is.
            _width.Snap(); _height.Snap(); _radius.Snap();
            ShowActivated = false;
            Show();
        }

        CompactLayer.IsHitTestVisible = _shape == Shape.Compact;
        ExpandedLayer.IsHitTestVisible = _shape == Shape.Expanded;
        Retarget();
        if (snap || !SystemParameters.ClientAreaAnimation) SnapAll();
        EnsureRendering();
    }

    private void Retarget()
    {
        switch (_shape)
        {
            case Shape.Expanded:
                _width.Target = ExpandedLayer.Width;
                _height.Target = Math.Max(CompactHeight, ExpandedLayer.ActualHeight);
                _radius.Target = ExpandedRadius;
                _expandMix.Target = 1;
                _presence.Target = 1;
                break;
            case Shape.Compact:
                _width.Target = Math.Max(CompactHeight, CompactLayer.ActualWidth);
                _height.Target = CompactHeight;
                _radius.Target = CompactHeight / 2;
                _expandMix.Target = 0;
                _presence.Target = 1;
                break;
            default:
                _width.Target = CompactHeight * 2;
                _height.Target = CompactHeight;
                _radius.Target = CompactHeight / 2;
                _expandMix.Target = 0;
                _presence.Target = 0;
                break;
        }
        if (_alwaysSnap) SnapAll();
        else EnsureRendering();
    }

    private void SnapAll()
    {
        _width.Snap(); _height.Snap(); _radius.Snap(); _presence.Snap(); _expandMix.Snap();
        ApplyGeometry();
        AnimateIndicators(0);
        if (_shape == Shape.Hidden && IsVisible) Hide();
    }

    // ===== Render loop: runs only while something moves =====

    private void EnsureRendering()
    {
        if (_rendering || !IsVisible) return;
        _rendering = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnRendering;
    }

    private void StopRendering()
    {
        if (!_rendering) return;
        _rendering = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = e is RenderingEventArgs r ? r.RenderingTime : TimeSpan.Zero;
        if (now == _lastFrame) return; // Rendering can fire twice per frame
        var dt = _lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Min((now - _lastFrame).TotalSeconds, 1 / 20.0);
        _lastFrame = now;
        _clock += dt;

        var motion = SystemParameters.ClientAreaAnimation;
        foreach (var spring in new[] { _width, _height, _radius, _presence, _expandMix })
        {
            if (motion) spring.Step(dt); else spring.Snap();
        }
        ApplyGeometry();
        var live = AnimateIndicators(dt);

        var settled = _width.IsSettled && _height.IsSettled && _radius.IsSettled && _presence.IsSettled && _expandMix.IsSettled;
        if (_shape == Shape.Hidden && _presence.Value < 0.01)
        {
            StopRendering();
            Hide();
            return;
        }
        if (settled && (!live || !motion)) StopRendering();
    }

    private void ApplyGeometry()
    {
        var w = Math.Max(1, _width.Value);
        var h = Math.Max(1, _height.Value);
        var r = Math.Clamp(_radius.Value, 0, h / 2);
        Island.Width = w;
        Island.Height = h;
        var corner = new CornerRadius(r);
        Surface.CornerRadius = corner;
        Sheen.CornerRadius = corner;
        ContentHost.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);

        var presence = Math.Clamp(_presence.Value, 0, 1);
        Island.Opacity = presence;
        IslandScale.ScaleX = IslandScale.ScaleY = 0.86 + 0.14 * presence;

        // Crossfade: the pill's content leaves quickly, the card's arrives once there's room for it.
        var mix = Math.Clamp(_expandMix.Value, 0, 1);
        CompactLayer.Opacity = Math.Clamp(1 - mix * 2.2, 0, 1);
        ExpandedLayer.Opacity = Math.Clamp((mix - 0.4) / 0.6, 0, 1);
    }

    /// <summary>Moves the live indicator for the current activity. Returns true while it needs frames.</summary>
    private bool AnimateIndicators(double dt)
    {
        var a = _activity;
        var busyInCard = _shape == Shape.Expanded && IsBusy;
        StatusDot.Visibility = busyInCard ? Visibility.Visible : Visibility.Collapsed;
        if (busyInCard && SystemParameters.ClientAreaAnimation)
            StatusDot.Opacity = 0.45 + 0.55 * (0.5 + 0.5 * Math.Sin(_clock * 4));
        // Leaving: keep the last indicator so it fades out with the pill instead of blinking off.
        if (a == Activity.None) return busyInCard;

        var bars = a is Activity.Listening or Activity.Speaking;
        foreach (var bar in _bars) bar.Visibility = bars ? Visibility.Visible : Visibility.Collapsed;
        Spark.Visibility = a == Activity.Thinking ? Visibility.Visible : Visibility.Collapsed;
        Spinner.Visibility = a == Activity.Task ? Visibility.Visible : Visibility.Collapsed;
        DoneMark.Visibility = a == Activity.Done ? Visibility.Visible : Visibility.Collapsed;
        ErrorDot.Visibility = a == Activity.Error ? Visibility.Visible : Visibility.Collapsed;

        var motion = SystemParameters.ClientAreaAnimation;
        var t = _clock;

        if (bars)
        {
            double level;
            if (a == Activity.Listening)
            {
                // Fast attack, slow release: speech reads as speech, not flicker.
                var target = _viewModel.InputLevel;
                var rate = target > _smoothedLevel ? 22 : 7;
                _smoothedLevel += (target - _smoothedLevel) * Math.Min(1, dt * rate);
                level = 0.12 + 0.88 * _smoothedLevel;
            }
            else
            {
                // No playback level is available, so speaking gets a calm synthetic rhythm.
                level = 0.45 + 0.3 * Math.Sin(t * 5.1) * Math.Sin(t * 2.3 + 0.7);
            }

            for (var i = 0; i < _bars.Length; i++)
            {
                var wobble = motion ? 0.78 + 0.22 * Math.Sin(t * (7 + i * 1.3) + BarPhase[i]) : 1;
                var target = Math.Clamp(4 + 14 * level * BarProfile[i] * wobble, 4, 18);
                var hgt = dt == 0 ? target : _bars[i].Height + (target - _bars[i].Height) * Math.Min(1, dt * 20);
                _bars[i].Height = hgt;
                Canvas.SetTop(_bars[i], (18 - hgt) / 2);
            }
        }

        if (a == Activity.Thinking && motion)
        {
            // Ping-pong through the frames at the cursor's pace, so both read as one "thinking".
            var step = (int)(t / SparkFrameSeconds);
            var period = (SparkFrames.Length - 1) * 2;
            var p = step % period;
            Spark.Text = SparkFrames[p < SparkFrames.Length ? p : period - p];
        }

        if (a == Activity.Task && motion)
            SpinnerRotation.Angle = t * 400 % 360;

        return (_shape == Shape.Compact && a is Activity.Listening or Activity.Speaking or Activity.Thinking or Activity.Task) || busyInCard;
    }

    private void UpdateCompactContent()
    {
        static string OneLine(string? s) =>
            string.Join(' ', (s ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();

        var (text, emphasis) = _activity switch
        {
            Activity.Listening => ("Listening", false),
            Activity.Thinking => (OneLine(_viewModel.LastPromptText) is { Length: > 0 } q ? q : "Thinking", false),
            Activity.Speaking => (OneLine(_viewModel.ResponseText) is { Length: > 0 } s ? s : "Speaking", true),
            Activity.Task => (OneLine(_viewModel.AgentProgressText) is { Length: > 0 } p ? p : "Working on your task", false),
            Activity.Done => (OneLine(_viewModel.ResponseText) is { Length: > 0 } d ? d : "Done", true),
            Activity.Error => ("Something went wrong. Click to see what", true),
            _ => (CompactText.Text, true),
        };
        CompactText.Text = text;
        // What Clicky says is primary; what it's doing (or what you asked) is secondary.
        CompactText.Foreground = (Brush)FindResource(emphasis ? "TextPrimary" : "TextSecondary");
    }

    // ===== Placement =====

    private void PlaceOnCursorMonitor()
    {
        var work = ClickyWindows.CursorWorkArea();
        Left = work.Left + (work.Width - Width) / 2;
        Top = work.Top;
    }

    // ===== Input =====

    private void Compact_Click(object sender, MouseButtonEventArgs e)
    {
        _peekUntil = DateTime.MinValue;
        _showReply = _viewModel.HasResponseText || _viewModel.HasError || _viewModel.LastPromptText is not null;
        _expanded = true;
        Evaluate();
        ClickyWindows.TakeForeground(this);
        PromptInput.Focus();
    }

    private void OnDeactivated()
    {
        if (_hidingForMarkup || !_expanded || !IsVisible) return;
        Collapse();
    }

    /// <summary>Esc or clicking elsewhere: a running turn shrinks back to the pill, otherwise the island leaves.</summary>
    private void Collapse()
    {
        _expanded = false;
        if (!IsBusy)
        {
            SetMarks(null);
            MarksDiscarded?.Invoke();
        }
        Evaluate();
    }

    private void PromptInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        Placeholder.Visibility = string.IsNullOrEmpty(PromptInput.Text) ? Visibility.Visible : Visibility.Collapsed;

        // "@research ..." is always a task.
        var text = PromptInput.Text;
        if (text.StartsWith('@') && AgentNames.Any(n => text.StartsWith("@" + n + " ", StringComparison.OrdinalIgnoreCase)))
            DoMode.IsChecked = true;
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (Placeholder is null || SpeakReplyCheck is null || DrawButton is null) return; // during InitializeComponent
        var isTask = DoMode.IsChecked == true;
        var isGuide = GuideMode.IsChecked == true;
        Placeholder.Text = isTask
            ? "A task for Clicky to do…" + (AgentNames.Count > 0 ? "    " + string.Join("  ", AgentNames.Select(n => "@" + n)) : "")
            : isGuide ? "What do you want to learn to do?" : "Ask about your screen…";
        // Task results are read, not spoken: the option has no job in Do mode.
        SpeakReplyCheck.Visibility = !isTask && _speechAvailable ? Visibility.Visible : Visibility.Collapsed;
        SpeakReplyCheck.Content = isGuide ? "Speak steps" : "Speak reply";
        // Marks explain a question; tasks and guides don't use them.
        DrawButton.Visibility = isTask || isGuide ? Visibility.Collapsed : Visibility.Visible;
    }

    private void PromptInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Collapse();
                e.Handled = true;
                break;

            case Key.Enter when (Keyboard.Modifiers & ModifierKeys.Shift) != 0:
                var caret = PromptInput.CaretIndex;
                PromptInput.Text = PromptInput.Text.Insert(caret, Environment.NewLine);
                PromptInput.CaretIndex = caret + Environment.NewLine.Length;
                e.Handled = true;
                break;

            case Key.Enter:
                Submit();
                e.Handled = true;
                break;
        }
    }

    private void Draw_Click(object sender, RoutedEventArgs e) => DrawRequested?.Invoke();

    private void RemoveMarks_Click(object sender, RoutedEventArgs e)
    {
        SetMarks(null);
        MarksDiscarded?.Invoke();
        PromptInput.Focus();
    }

    private void UpdateStatus()
    {
        StatusText.Text = _showingTask && _viewModel.AgentProgressText is { } progress
            ? progress
            : _viewModel.VoiceState switch
            {
                VoiceState.Listening => "Listening…",
                VoiceState.Processing => "Thinking…",
                VoiceState.Responding => "Speaking…",
                _ => _showingTask && _showReply ? "Task finished" : _viewModel.LlmModelDisplay,
            };
        StatusText.ToolTip = StatusText.Text;
    }

    protected override void OnClosed(EventArgs e)
    {
        StopRendering();
        _peekTimer?.Stop();
        _viewModel.PropertyChanged -= OnViewModelChanged;
        base.OnClosed(e);
    }
}
