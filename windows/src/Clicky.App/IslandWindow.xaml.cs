using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Clicky.Companion;
using Clicky.Overlay;

namespace Clicky.App;

/// <summary>A page of the island's full panel.</summary>
public enum PanelPage { Chat, Settings, Knowledge }

/// <summary>
/// Clicky's dynamic island: one glass surface at the top of the screen that
/// shows what Clicky is doing (listening, thinking, speaking, working on a
/// task, reply ready) as a compact pill, expands into the prompt and reply
/// card (Ctrl+Alt+Space, tray "Ask…", or a click on the pill), and grows
/// further into the full panel: sessions and library on the left, Settings at
/// the top right, Quit at the bottom (expand button, tray icon, Settings).
/// Nothing is on screen while Clicky is idle.
///
/// All three sizes are the same surface moved by the same springs, so every
/// change of size is one continuous motion.
///
/// The window is excluded from screen capture, so it can stay open while
/// Clicky screenshots what is behind it.
/// </summary>
public partial class IslandWindow : Window, IReportState, ICopySource
{
    /// <summary>Right-click on the card's reply or the turn in progress: copy its question or reply.</summary>
    public IEnumerable<KeyValuePair<string, string>> CopyItems(DependencyObject source)
    {
        var onReply = source is Visual v && ReplyArea.IsVisible && ReplyArea.IsAncestorOf(v);
        if (!onReply && !SessionContent.IsInLiveTurn(source)) yield break;
        if (_viewModel.LastPromptText is { Length: > 0 } prompt) yield return new("Copy question", prompt);
        if ((_viewModel.ResponseText ?? _viewModel.LastError) is { Length: > 0 } reply) yield return new("Copy reply", reply);
    }

    /// <summary>For right-click reports: which shape the island is in and what it shows.</summary>
    public IEnumerable<KeyValuePair<string, string>> ReportState()
    {
        var shape = !_expanded ? "pill" : _panel ? "panel" : "card";
        yield return new("Island", shape + (_panel ? $", page {_page}" : "") + (_firstRun ? ", first run" : ""));
        yield return new("Next send", _guideNext ? "a guide (tray Guide…)" : "Claude picks: answer, guide or do");
        yield return new("Activity", _activity.ToString());
        if (StatusText.Text is { Length: > 0 } status) yield return new("Status line", status);
        if (PromptInput.Text is { Length: > 0 } typed) yield return new("Typed, not sent", typed);
    }

    private enum Shape { Hidden, Compact, Expanded, Panel }
    private enum Activity { None, Listening, Thinking, Speaking, Task, Done, Error }

    private const double CompactHeight = 36;
    private const double ExpandedRadius = 20;
    private const double CardWidth = 560;
    private const double PanelWidth = 900;
    private const double PanelHeight = 600;
    private const double SidebarWidth = 232;

    private CompanionViewModel _viewModel;
    private bool _speechAvailable;

    // Geometry and presence, all sprung so a retarget mid-flight stays smooth.
    private readonly Spring _width = new(CompactHeight);
    private readonly Spring _height = new(CompactHeight);
    private readonly Spring _radius = new(CompactHeight / 2);
    private readonly Spring _presence = new(0, stiffness: 300, dampingRatio: 1, epsilon: 0.002);
    private readonly Spring _expandMix = new(0, stiffness: 340, dampingRatio: 1, epsilon: 0.002);
    // The panel's own chrome (sidebar, header) fades with this; pages enter with _pageMix.
    private readonly Spring _panelMix = new(0, stiffness: 260, dampingRatio: 1, epsilon: 0.002);
    private readonly Spring _pageMix = new(1, stiffness: 300, dampingRatio: 0.9, epsilon: 0.002);

    private bool _expanded;
    private bool _panel;
    private bool _panelLayout;
    private bool _firstRun;
    private bool _wantsTaskbarButton;
    private PanelPage _page = PanelPage.Chat;
    private double _cardHeight = 160;
    private bool _showReply;
    private bool _showingTask;
    private bool _hidingForMarkup;
    private bool _alwaysSnap; // design-time renders have no frame clock
    private bool _syncingNav;
    private DateTime _peekUntil = DateTime.MinValue;
    private Shape _shape = Shape.Hidden;
    private Activity _activity = Activity.None;
    private SessionStore? _sessions;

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

    /// <summary>Raised when the user hands over a task ("@agent ..."); tasks Claude routes to "do" come through the manager.</summary>
    public event Action<string>? TaskSubmitted;

    /// <summary>Raised when the user starts a step-by-step guide: (goal, speak steps).</summary>
    public event Action<string, bool>? GuideSubmitted;

    /// <summary>The user wants to draw on / select parts of the screen.</summary>
    public event Action? DrawRequested;

    /// <summary>The user removed their marks, or closed the card (marks no longer needed).</summary>
    public event Action? MarksDiscarded;

    /// <summary>Settings were saved from the panel's Settings page.</summary>
    public event EventHandler? SettingsSaved;

    /// <summary>The welcome (first-run) panel was closed without saving.</summary>
    public event EventHandler? FirstRunClosed;

    /// <summary>Saved agent names, shown in the Do placeholder and matched after "@".</summary>
    public IReadOnlyList<string> AgentNames { get; set; } = Array.Empty<string>();

    /// <summary>The Claude accounts the Settings page lists, and how a new one is signed in.</summary>
    public ClaudeAccountStore? ClaudeAccounts { get; set; }
    public ClaudeAccountSignIn? ClaudeAccountSignIn { get; set; }

    /// <summary>Makes the view model the Settings page edits; called each time the page opens.</summary>
    public Func<SettingsViewModel>? SettingsFactory { get; set; }

    /// <summary>
    /// Design-time only (WpfSnapshot): renders the DataContext without animation.
    /// The view model's LlmModelDisplay picks what to render: "compact" the pill,
    /// "panel" / "panel-empty" / "panel-settings" / "panel-knowledge" the panel, anything else the card.
    /// </summary>
    public IslandWindow() : this(new CompanionViewModel(), speechAvailable: true)
    {
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is not CompanionViewModel vm) return;
            _viewModel.PropertyChanged -= OnViewModelChanged;
            _viewModel = vm;
            _viewModel.PropertyChanged += OnViewModelChanged;
            var design = vm.LlmModelDisplay ?? "";
            var compact = design == "compact";
            if (vm.IsAgentRunning)
            {
                AgentNames = new[] { "daily-brief", "desktop-operator", "research" };
                _showingTask = true;
            }
            if (compact)
            {
                if (vm.VoiceState == VoiceState.Idle && !vm.IsAgentRunning)
                    _peekUntil = DateTime.MaxValue;
            }
            else if (design.StartsWith("panel", StringComparison.Ordinal))
            {
                _expanded = _panel = true;
                Sessions = DesignData.SampleSessions(empty: design == "panel-empty");
                SettingsFactory = () => new SettingsViewModel(new SecretsStore(), new SettingsStore());
                _page = design switch
                {
                    _ when design.StartsWith("panel-settings", StringComparison.Ordinal) => PanelPage.Settings,
                    "panel-knowledge" => PanelPage.Knowledge,
                    _ => PanelPage.Chat,
                };
                if (_page == PanelPage.Settings)
                {
                    if (design == "panel-settings-voice")
                        SpeechServices.CloudVoiceProblem = SettingsViewModel.ElevenLabsProblem(402,
                            "{\"detail\":{\"status\":\"payment_required\",\"code\":\"paid_plan_required\"}}");
                    SettingsPage.Load(SettingsFactory(), vm);
                    var accounts = DesignData.SampleAccounts();
                    SettingsPage.ShowAccounts(accounts, null);
                    // "panel-settings-voice" etc. render one category.
                    if (design.Length > "panel-settings-".Length &&
                        Enum.TryParse<SettingsView.SettingsCategory>(design["panel-settings-".Length..], ignoreCase: true, out var category))
                        SettingsPage.ShowCategory(category);
                }
                // "panel-search-<words>" / "panel-filter-guides": the sidebar finding a chat.
                if (design.StartsWith("panel-search-", StringComparison.Ordinal))
                    SessionSearch.Text = design["panel-search-".Length..];
                if (design == "panel-filter-guides") FilterGuides.IsChecked = true;
            }
            else
            {
                _expanded = true;
                _showReply = vm.LastPromptText is not null;
                if (vm.LastPromptText is not null && !vm.IsAgentRunning && vm.VoiceState == VoiceState.Idle)
                {
                    // A finished turn: record it so the card shows its rate row.
                    var store = DesignData.SampleSessions(empty: true);
                    store.Record(new SessionTurn(DateTimeOffset.Now, SessionTurnMode.Ask, vm.LastPromptText, vm.ResponseText, vm.LastError));
                    Sessions = store;
                    if (design == "card-review-open") Loaded += (_, _) => CardReview.OpenFeedback(TurnRating.Bad);
                }
            }
            _alwaysSnap = true;
            UpdateStatus();
            // A mid-grey desktop stand-in, so the glass is judged against something.
            Stage.Background = new SolidColorBrush(Color.FromRgb(0x5A, 0x60, 0x6B));
            Height = compact ? 110 : _panel ? 690 : vm.ResponseText?.Length > 600 ? 620 : 380;
            Loaded += (_, _) => Evaluate(snap: true);
        };
    }

    public IslandWindow(CompanionViewModel viewModel, bool speechAvailable)
    {
        InitializeComponent();
        UpdateSpeakReplyIcon();
        _viewModel = viewModel;
        DataContext = viewModel;
        _bars = new[] { Bar0, Bar1, Bar2, Bar3, Bar4 };

        // Without a speech service there is nothing to toggle.
        SpeechAvailable = speechAvailable;

        _viewModel.PropertyChanged += OnViewModelChanged;
        SessionContent.ReviewSubmitted += SubmitReview;
        SessionContent.ReplayRequested += turn => ReplayGuideRequested?.Invoke(turn);
        SessionContent.RetryRequested += at =>
        {
            if (_sessions?.Get(at) is { } turn) RetryRequested?.Invoke(turn);
        };
        CompactLayer.SizeChanged += (_, _) => Retarget();
        ExpandedLayer.SizeChanged += (_, _) =>
        {
            if (!_panelLayout && ExpandedLayer.ActualHeight > 0) _cardHeight = ExpandedLayer.ActualHeight;
            Retarget();
        };
        Island.MouseEnter += (_, _) => ExtendPeek(TimeSpan.FromSeconds(3));
        Deactivated += (_, _) => OnDeactivated();
        SettingsPage.SettingsSaved += (_, _) => OnSettingsSaved();
        UpdateStatus();
    }

    /// <summary>Whether replies can be spoken (a speech service is set up); the option shows only then.</summary>
    public bool SpeechAvailable
    {
        get => _speechAvailable;
        set
        {
            _speechAvailable = value;
            SpeakReplyCheck.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>The saved sessions the panel lists and the chat page shows.</summary>
    public SessionStore? Sessions
    {
        get => _sessions;
        set
        {
            if (_sessions is not null) _sessions.Changed -= OnSessionsChanged;
            _sessions = value;
            if (_sessions is not null) _sessions.Changed += OnSessionsChanged;
            RefreshSessions();
        }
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

    /// <summary>Grows the island into the full panel, on <paramref name="page"/>.</summary>
    public void OpenPanel(PanelPage page = PanelPage.Chat)
    {
        _peekUntil = DateTime.MinValue;
        var wasShowingPanel = _shape == Shape.Panel && IsVisible;
        _panel = true;
        _expanded = true;
        ShowPage(page, animate: wasShowingPanel);
        Evaluate();
        ClickyWindows.TakeForeground(this);
        if (page == PanelPage.Chat) PromptInput.Focus();
    }

    /// <summary>
    /// First launch: the panel opens on Settings as a welcome, with sessions and
    /// the library locked until the user saves (closing it quits, as before).
    /// </summary>
    public void OpenFirstRun()
    {
        _firstRun = true;
        ApplyFirstRunLock();
        OpenPanel(PanelPage.Settings);
    }

    /// <summary>Sends what is in the input box.</summary>
    public void Submit()
    {
        var text = PromptInput.Text.Trim();
        if (text.Length == 0) return;
        PromptInput.Clear();
        var guide = _guideNext;
        SetGuideNext(false);
        // One chat: Claude decides whether to answer, guide or do it. Two explicit
        // ways remain: "@agent …" names an agent, and the tray's Guide… asks for a guide.
        if (guide)
            GuideSubmitted?.Invoke(text, SpeakReplies);
        else if (NamesAgent(text))
            SubmitTask(text);
        else
            SubmitText(text, SpeakReplies);
    }

    /// <summary>The user pressed Stop: a running task when one is shown, otherwise the reply in progress.</summary>
    public event Action<bool>? StopRequested;

    private void StopTurn_Click(object sender, RoutedEventArgs e) =>
        StopRequested?.Invoke(_showingTask && _viewModel.IsAgentRunning);

    /// <summary>A turn the user wants to run again (it failed): its words and how it was asked.</summary>
    public event Action<SessionTurn>? RetryRequested;

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.LastPromptText is not { Length: > 0 } prompt) return;
        var last = _sessions?.Current?.Turns.LastOrDefault();
        RetryRequested?.Invoke(last is not null && last.Prompt == prompt.Trim()
            ? last
            : new SessionTurn(DateTimeOffset.Now, _showingTask ? SessionTurnMode.Do : SessionTurnMode.Ask, prompt, null));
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
        _panel = false;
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
        if (has) SetGuideNext(false); // marks explain a question
    }

    /// <summary>The tray's Guide…: the next thing typed starts a guide without asking Claude to decide.</summary>
    public void SelectGuideMode() => SetGuideNext(true);

    /// <summary>Whether the user wants replies (and guide steps) read aloud.</summary>
    public bool SpeakReplies => _speechAvailable && SpeakReplyCheck.IsChecked == true;

    // Segoe MDL2 Assets: Volume and Mute, the same pair as the guide card's button.
    private static readonly string SpeakerGlyph = char.ConvertFromUtf32(0xE767);
    private static readonly string MutedGlyph = char.ConvertFromUtf32(0xE74F);

    private void SpeakReply_Changed(object sender, RoutedEventArgs e) => UpdateSpeakReplyIcon();

    private void UpdateSpeakReplyIcon()
    {
        var on = SpeakReplyCheck.IsChecked == true;
        SpeakReplyIcon.Text = on ? SpeakerGlyph : MutedGlyph;
        SpeakReplyCheck.ToolTip = on ? "Replies are read aloud. Click to stop." : "Replies aren't read aloud. Click to hear them.";
        System.Windows.Automation.AutomationProperties.SetName(SpeakReplyCheck, on ? "Speak reply: on" : "Speak reply: off");
    }

    /// <summary>Raised when the user asks to run a recorded guide again (session page).</summary>
    public event Action<TurnRef>? ReplayGuideRequested;

    public const string DefaultPlaceholder = "Ask, or say what to show you or do…";

    private bool _guideNext;

    private void SetGuideNext(bool on)
    {
        _guideNext = on;
        Placeholder.Text = on ? "What do you want to learn to do?" : DefaultPlaceholder;
    }

    private bool NamesAgent(string text) =>
        text.StartsWith('@') && AgentNames.Any(n => text.StartsWith("@" + n + " ", StringComparison.OrdinalIgnoreCase));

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
                UpdateCardReview();
                break;
            }
            case nameof(CompanionViewModel.IsAgentRunning):
                if (!_viewModel.IsAgentRunning && _showingTask && !_expanded) StartPeek();
                UpdateCardReview();
                break;
            case nameof(CompanionViewModel.InputLevel):
                return; // read every frame by the render loop
            case nameof(CompanionViewModel.ResponseText) or nameof(CompanionViewModel.LastError)
                when _expanded && _showReply && !_panelLayout:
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
        _shape = _panel ? Shape.Panel
            : _expanded ? Shape.Expanded
            : _activity != Activity.None ? Shape.Compact
            : Shape.Hidden;

        // Into the panel the layout switches at once (the island's growth reveals it);
        // out of it, only once the sidebar has faded (OnRendering), so it never pops.
        if (_shape == Shape.Panel && !_panelLayout) ApplyLayout(panel: true);
        UpdatePageVisibility();
        UpdateCompactContent();

        // The panel behaves like a window: other apps can come in front of it.
        // The pill and the card float above everything, as an island does.
        // The first-run welcome stays on top so it can't open hidden behind a maximized app.
        var topmost = _shape != Shape.Panel || _firstRun;
        if (Topmost != topmost) Topmost = topmost;

        // As a window, the panel gets a taskbar button so it can always be found again.
        // Applied after Show() below too, since the style needs the window handle.
        _wantsTaskbarButton = _shape == Shape.Panel;
        if (IsVisible) ClickyWindows.SetTaskbarButton(this, _wantsTaskbarButton);

        if (_shape != Shape.Hidden && !IsVisible)
        {
            PlaceOnCursorMonitor();
            // Grow out of a small pill at the top edge, like the island it is.
            _width.Snap(); _height.Snap(); _radius.Snap();
            ShowActivated = false;
            Show();
            ClickyWindows.SetTaskbarButton(this, _wantsTaskbarButton);
        }

        CompactLayer.IsHitTestVisible = _shape == Shape.Compact;
        ExpandedLayer.IsHitTestVisible = _shape is Shape.Expanded or Shape.Panel;
        Retarget();
        if (snap || !SystemParameters.ClientAreaAnimation) SnapAll();
        EnsureRendering();
    }

    private void Retarget()
    {
        switch (_shape)
        {
            case Shape.Panel:
                _width.Target = PanelWidth;
                _height.Target = PanelHeight;
                _radius.Target = ExpandedRadius;
                _expandMix.Target = 1;
                _panelMix.Target = 1;
                _presence.Target = 1;
                break;
            case Shape.Expanded:
                _width.Target = CardWidth;
                // While the panel layout is still up (sidebar fading), aim for the card's last height.
                _height.Target = Math.Max(CompactHeight, _panelLayout ? _cardHeight : ExpandedLayer.ActualHeight);
                _radius.Target = ExpandedRadius;
                _expandMix.Target = 1;
                _panelMix.Target = 0;
                _presence.Target = 1;
                break;
            case Shape.Compact:
                _width.Target = Math.Max(CompactHeight, CompactLayer.ActualWidth);
                _height.Target = CompactHeight;
                _radius.Target = CompactHeight / 2;
                _expandMix.Target = 0;
                _panelMix.Target = 0;
                _presence.Target = 1;
                break;
            default:
                _width.Target = CompactHeight * 2;
                _height.Target = CompactHeight;
                _radius.Target = CompactHeight / 2;
                _expandMix.Target = 0;
                _panelMix.Target = 0;
                _presence.Target = 0;
                break;
        }
        if (_alwaysSnap) SnapAll();
        else EnsureRendering();
    }

    private void SnapAll()
    {
        _width.Snap(); _height.Snap(); _radius.Snap(); _presence.Snap(); _expandMix.Snap();
        _panelMix.Snap(); _pageMix.Snap();
        if (_panelLayout && _shape != Shape.Panel) ApplyLayout(panel: false);
        ApplyGeometry();
        AnimateIndicators(0);
        if (_shape == Shape.Hidden && IsVisible) Hide();
    }

    // ===== Panel layout and pages =====

    /// <summary>Switches the expanded layer between the card and the panel arrangement.</summary>
    private void ApplyLayout(bool panel)
    {
        _panelLayout = panel;
        ExpandedLayer.Width = panel ? PanelWidth : CardWidth;
        ExpandedLayer.Height = panel ? PanelHeight : double.NaN;
        SidebarColumn.Width = new GridLength(panel ? SidebarWidth : 0);
        Sidebar.Visibility = panel ? Visibility.Visible : Visibility.Collapsed;
        PanelHeader.Visibility = panel ? Visibility.Visible : Visibility.Collapsed;
        ExpandButton.Visibility = panel ? Visibility.Collapsed : Visibility.Visible;
        UpdatePageVisibility();
    }

    private void ShowPage(PanelPage page, bool animate = true)
    {
        var changed = page != _page;
        _page = page;
        if (page == PanelPage.Settings && SettingsFactory is not null)
        {
            SettingsPage.Load(SettingsFactory(), _viewModel, _firstRun);
            SettingsPage.ShowAccounts(ClaudeAccounts, ClaudeAccountSignIn);
        }
        if (page == PanelPage.Knowledge)
            KnowledgePage.Refresh();
        UpdatePageVisibility();

        // A new page settles in: a short fade and an 8 px rise, on the same spring clock.
        if (changed && animate && SystemParameters.ClientAreaAnimation && !_alwaysSnap)
        {
            _pageMix.Reset(0);
            _pageMix.Target = 1;
            EnsureRendering();
        }
    }

    private void UpdatePageVisibility()
    {
        var page = _panelLayout ? _page : PanelPage.Chat;
        static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

        ReplyArea.Visibility = Show(!_panelLayout && _showReply);
        SessionPage.Visibility = Show(_panelLayout && page == PanelPage.Chat);
        SettingsPage.Visibility = Show(_panelLayout && page == PanelPage.Settings);
        KnowledgePage.Visibility = Show(_panelLayout && page == PanelPage.Knowledge);

        // The prompt belongs to the conversation; library and settings pages don't send anything.
        var composer = Show(page == PanelPage.Chat);
        ComposerTop.Visibility = composer;
        ComposerFooter.Visibility = composer;

        PanelTitle.Text = page switch
        {
            PanelPage.Settings => _firstRun ? "Welcome to Clicky Claude" : "Settings",
            PanelPage.Knowledge => "Knowledge",
            _ => _sessions?.Current?.Title is { Length: > 0 } title ? title : "New chat",
        };

        _syncingNav = true;
        // One selected row in the sidebar: the session while chatting, the page otherwise.
        SessionsList.SelectedItem = page == PanelPage.Chat
            ? _sessionItems.FirstOrDefault(i => i.Id == _sessions?.Current?.Id)
            : null;
        SettingsButton.IsChecked = page == PanelPage.Settings;
        KnowledgeNav.IsChecked = page == PanelPage.Knowledge;
        _syncingNav = false;
    }

    private void ApplyFirstRunLock()
    {
        var locked = _firstRun;
        SessionsList.IsEnabled = !locked;
        NewChatButton.IsEnabled = !locked;
        SessionSearch.IsEnabled = !locked;
        SessionFilters.IsEnabled = !locked;
        LibraryNav.IsEnabled = !locked;
        SettingsButton.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        CollapseButton.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSettingsSaved()
    {
        if (_firstRun)
        {
            // Welcome done: unlock the panel and show where conversations go.
            _firstRun = false;
            ApplyFirstRunLock();
            ShowPage(PanelPage.Chat);
        }
        SettingsSaved?.Invoke(this, EventArgs.Empty);
    }

    // ===== Sessions =====

    private void OnSessionsChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(RefreshSessions);

    private void RefreshSessions()
    {
        if (_sessions is null)
        {
            SessionsList.ItemsSource = null;
            SessionContent.ShowSession(null, _viewModel.PushToTalkShortcutDisplay);
            return;
        }

        var now = DateTimeOffset.Now;
        var query = SessionSearch.Text.Trim();
        var items = _sessions.Find(query, _sessionFilter)
            .Select(m => new SessionListItem(m.Session.Id, m.Session.Title, m.Session.DayGroup(now), m.Session.MainKind, m.Snippet))
            .ToList();
        var view = new ListCollectionView(items);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SessionListItem.Group)));

        _sessionItems = items;
        _syncingNav = true;
        SessionsList.ItemsSource = view;
        SessionsList.SelectedItem = _page == PanelPage.Chat
            ? items.FirstOrDefault(i => i.Id == _sessions.Current?.Id)
            : null;
        _syncingNav = false;

        // Say why the list is empty when a search or filter hides everything.
        var filtered = query.Length > 0 || _sessionFilter != SessionKinds.None;
        NoSessionsText.Visibility = items.Count == 0 && filtered ? Visibility.Visible : Visibility.Collapsed;
        NoSessionsText.Text = query.Length > 0
            ? $"No {FilterNoun()} with “{query}”."
            : $"No {FilterNoun()} yet.";

        SessionContent.ShowSession(_sessions.Current, _viewModel.PushToTalkShortcutDisplay);
        UpdateCardReview();
        UpdatePageVisibility();
    }

    // ===== Reviews =====

    private TurnRef? _cardReviewTurn;

    /// <summary>
    /// The card's rate row belongs to the turn it shows: the current session's last
    /// turn, once it has finished and been recorded. Hidden while Clicky works.
    /// </summary>
    private void UpdateCardReview()
    {
        TurnRef? target = null;
        if (!IsBusy && _sessions?.Current is { Turns.Count: > 0 } session)
        {
            var last = session.Turns[^1];
            if (last.Prompt == _viewModel.LastPromptText?.Trim())
                target = new TurnRef(session.Id, session.Turns.Count - 1);
        }

        if (target != _cardReviewTurn)
        {
            _cardReviewTurn = target;
            // Only a new turn resets the row, so a comment being typed survives refreshes.
            CardReview.Rating = target is null ? null : _sessions!.Get(target)?.Rating;
        }
        CardReview.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void CardReview_Submitted(object? sender, TurnReviewEventArgs e)
    {
        if (_cardReviewTurn is { } turn) SubmitReview(turn, e.Rating, e.Feedback);
    }

    private void SubmitReview(TurnRef turn, TurnRating rating, string? feedback)
    {
        try
        {
            _sessions?.Review(turn, rating, feedback);
            DebugLog.Write($"[REVIEW] session={turn.SessionId} turn={turn.Index} rating={rating} feedbackChars={feedback?.Length ?? 0}");
        }
        catch (System.IO.IOException ex)
        {
            DebugLog.Write("[REVIEW] could not save", ex);
        }
    }

    private void SessionsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingNav || SessionsList.SelectedItem is not SessionListItem item || _sessions is null) return;
        if (_sessions.Current?.Id != item.Id) _sessions.Open(item.Id);
        ShowPage(PanelPage.Chat);
        PromptInput.Focus();
    }

    private void NewChat_Click(object sender, RoutedEventArgs e)
    {
        _sessions?.StartNew();
        ShowPage(PanelPage.Chat);
        PromptInput.Focus();
    }

    // ===== Finding a chat: search and kind filters =====

    private SessionKinds _sessionFilter = SessionKinds.None;

    private string FilterNoun() => _sessionFilter switch
    {
        SessionKinds.Task => "chats with tasks",
        SessionKinds.Guide => "chats with guides",
        SessionKinds.Agent => "chats with agents",
        _ => "chats",
    };

    private void SessionFilter_Checked(object sender, RoutedEventArgs e)
    {
        _sessionFilter = sender == FilterTasks ? SessionKinds.Task
            : sender == FilterGuides ? SessionKinds.Guide
            : sender == FilterAgents ? SessionKinds.Agent
            : SessionKinds.None;
        if (IsLoaded) RefreshSessions();
    }

    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(180) };

    private void SessionSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var empty = SessionSearch.Text.Length == 0;
        SessionSearchHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        // Searching reads every saved chat: wait for a pause in typing.
        _searchDelay.Stop();
        _searchDelay.Tick -= OnSearchDelay;
        _searchDelay.Tick += OnSearchDelay;
        _searchDelay.Start();
    }

    private void OnSearchDelay(object? sender, EventArgs e)
    {
        _searchDelay.Stop();
        RefreshSessions();
    }

    private void SessionSearch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SessionSearch.Text.Length > 0)
        {
            SessionSearch.Clear();
            e.Handled = true;
        }
        else if (e.Key is Key.Down or Key.Enter && SessionsList.Items.Count > 0)
        {
            // Into the results with the keyboard; Enter opens the first one.
            SessionsList.Focus();
            if (e.Key == Key.Enter) SessionsList.SelectedIndex = 0;
            e.Handled = true;
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SessionSearch.Clear();
        SessionSearch.Focus();
    }

    /// <summary>A row in the sidebar: the chat, its icon, and where a search found it.</summary>
    private sealed record SessionListItem(string Id, string Title, string Group, SessionKinds Kind = SessionKinds.None, string? Snippet = null)
    {
        public string Icon => Kind switch
        {
            SessionKinds.Agent => "",
            SessionKinds.Task => "",
            SessionKinds.Guide => "",
            _ => "",
        };

        public string KindName => Kind switch
        {
            SessionKinds.Agent => "Has work handed to an @agent",
            SessionKinds.Task => "Has a task Claude did",
            SessionKinds.Guide => "Has a step-by-step guide",
            _ => "Chat",
        };

        public bool HasSnippet => !string.IsNullOrEmpty(Snippet);
    }
    private List<SessionListItem> _sessionItems = new();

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
        var springs = new[] { _width, _height, _radius, _presence, _expandMix, _panelMix, _pageMix };
        foreach (var spring in springs)
        {
            if (motion) spring.Step(dt); else spring.Snap();
        }

        // Leaving the panel: once the sidebar has faded, fall back to the card layout.
        if (_panelLayout && _shape != Shape.Panel && _panelMix.Value < 0.08)
        {
            ApplyLayout(panel: false);
            Retarget();
        }

        ApplyGeometry();
        var live = AnimateIndicators(dt);

        var settled = springs.All(s => s.IsSettled);
        if (_shape == Shape.Hidden && _presence.Value < 0.01)
        {
            StopRendering();
            if (_panelLayout) ApplyLayout(panel: false);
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

        // Content stays centred while the island grows around it, so every size
        // change reveals from the middle outward, the way the island itself grows.
        Canvas.SetLeft(ExpandedLayer, Math.Round((w - ExpandedLayer.Width) / 2));

        // Crossfade: the pill's content leaves quickly, the card's arrives once there's room for it.
        var mix = Math.Clamp(_expandMix.Value, 0, 1);
        CompactLayer.Opacity = Math.Clamp(1 - mix * 2.2, 0, 1);
        ExpandedLayer.Opacity = Math.Clamp((mix - 0.4) / 0.6, 0, 1);

        // The panel's own chrome follows the panel spring; a new page rises into place.
        var panel = Math.Clamp(_panelMix.Value, 0, 1);
        Sidebar.Opacity = panel;
        PanelHeader.Opacity = panel;
        var page = Math.Clamp(_pageMix.Value, 0, 1);
        PageHost.Opacity = page;
        PageShift.Y = (1 - page) * 8;
    }

    /// <summary>Moves the live indicator for the current activity. Returns true while it needs frames.</summary>
    private bool AnimateIndicators(double dt)
    {
        var a = _activity;
        var busyInCard = _shape is Shape.Expanded or Shape.Panel && IsBusy;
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
        // The panel is a place you work in (copying a key from the browser, say): it stays.
        if (_hidingForMarkup || !_expanded || _panel || !IsVisible) return;
        Collapse();
    }

    /// <summary>Esc or clicking elsewhere: a running turn shrinks back to the pill, otherwise the island leaves.</summary>
    private void Collapse()
    {
        if (_firstRun)
        {
            FirstRunClosed?.Invoke(this, EventArgs.Empty);
            return;
        }

        _panel = false;
        _expanded = false;
        if (!IsBusy)
        {
            SetMarks(null);
            MarksDiscarded?.Invoke();
        }
        SetGuideNext(false); // the tray's Guide… lasts for one send, not past a close
        Evaluate();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Esc closes; but first it closes an open dropdown, as everywhere else.
        if (e.Key == Key.Escape && !(Keyboard.FocusedElement is DependencyObject d && IsInOpenDropDown(d)))
        {
            Collapse();
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private static bool IsInOpenDropDown(DependencyObject element)
    {
        for (var node = element; node is not null; node = VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node))
        {
            if (node is ComboBox { IsDropDownOpen: true }) return true;
            if (node is ComboBoxItem) return true;
        }
        return false;
    }

    private void ExpandPanel_Click(object sender, RoutedEventArgs e) => OpenPanel(PanelPage.Chat);

    private void CollapsePanel_Click(object sender, RoutedEventArgs e)
    {
        _panel = false;
        _expanded = true;
        _page = PanelPage.Chat;
        Evaluate();
        PromptInput.Focus();
    }

    private void Settings_Click(object sender, RoutedEventArgs e) =>
        ShowPage(_page == PanelPage.Settings ? PanelPage.Chat : PanelPage.Settings);

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingNav) return;
        if (ReferenceEquals(sender, KnowledgeNav)) ShowPage(PanelPage.Knowledge);
    }

    private void Quit_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    private void PromptInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        Placeholder.Visibility = string.IsNullOrEmpty(PromptInput.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PromptInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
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
        // Listening ends when the keys are let go; everything after that can be stopped.
        StopTurnButton.Visibility = IsBusy && _viewModel.VoiceState != VoiceState.Listening ? Visibility.Visible : Visibility.Collapsed;

        // The panel's chat shows the turn in progress above the recorded ones.
        var running = _viewModel.VoiceState is VoiceState.Processing or VoiceState.Responding
            || (_showingTask && _viewModel.IsAgentRunning);
        SessionContent.ShowLive(running, _viewModel.LastPromptText, _viewModel.ResponseText ?? _viewModel.LastError, StatusText.Text);
    }

    protected override void OnClosed(EventArgs e)
    {
        StopRendering();
        _peekTimer?.Stop();
        _viewModel.PropertyChanged -= OnViewModelChanged;
        if (_sessions is not null) _sessions.Changed -= OnSessionsChanged;
        base.OnClosed(e);
    }
}
