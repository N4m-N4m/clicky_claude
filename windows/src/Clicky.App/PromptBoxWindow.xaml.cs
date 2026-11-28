using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>
/// The typed-prompt box (Ctrl+Alt+Space or tray "Ask…"). The user types, the
/// reply streams into the same card. The window is excluded from screen
/// capture, so it can stay open while Clicky screenshots what is behind it.
/// </summary>
public partial class PromptBoxWindow : Window
{
    private CompanionViewModel _viewModel;
    private bool _turnStartedHere;

    /// <summary>Raised when the user asks a question: (text, speakReply).</summary>
    public event Action<string, bool>? PromptSubmitted;

    /// <summary>Raised when the user hands over a task (Do mode): the text, possibly "@agent ...".</summary>
    public event Action<string>? TaskSubmitted;

    /// <summary>Raised when the user starts a step-by-step guide: (goal, speak steps).</summary>
    public event Action<string, bool>? GuideSubmitted;

    /// <summary>The user wants to draw on / select parts of the screen.</summary>
    public event Action? DrawRequested;

    /// <summary>The user removed their marks, or closed the box (marks no longer needed).</summary>
    public event Action? MarksDiscarded;

    /// <summary>Saved agent names, shown in the Do placeholder and matched after "@".</summary>
    public IReadOnlyList<string> AgentNames { get; set; } = Array.Empty<string>();

    private bool _showingTask;
    private readonly bool _speechAvailable;

    /// <summary>Design-time only (WpfSnapshot, XAML designer): shows the reply area for whatever DataContext is set.</summary>
    public PromptBoxWindow() : this(new CompanionViewModel(), speechAvailable: true)
    {
        _turnStartedHere = true;
        ReplyArea.Visibility = Visibility.Visible;
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is not CompanionViewModel vm) return;
            _viewModel.PropertyChanged -= OnViewModelChanged;
            _viewModel = vm;
            _viewModel.PropertyChanged += OnViewModelChanged;
            if (vm.IsAgentRunning)
            {
                AgentNames = new[] { "daily-brief", "desktop-operator", "inbox-triage", "research" };
                DoMode.IsChecked = true;
                _showingTask = true;
            }
            UpdateStatus();
        };
    }

    public PromptBoxWindow(CompanionViewModel viewModel, bool speechAvailable)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        // Without a speech service there is nothing to toggle.
        _speechAvailable = speechAvailable;
        SpeakReplyCheck.Visibility = speechAvailable ? Visibility.Visible : Visibility.Collapsed;
        SpeakReplyCheck.IsChecked = false;

        _viewModel.PropertyChanged += OnViewModelChanged;
        Deactivated += (_, _) =>
        {
            if (_hidingForMarkup || IsBusy || !IsVisible) return;
            Dismiss();
        };
        UpdateStatus();
    }

    // A running task keeps the box open while focus moves to its confirmation windows.
    private bool IsBusy => _viewModel.VoiceState is VoiceState.Processing or VoiceState.Responding
        || (_showingTask && _viewModel.IsAgentRunning);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Leave this window out of every screenshot (Windows 10 2004+), so the
        // model sees the app behind it, not the prompt box.
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE))
            DebugLog.Write($"[TYPE] SetWindowDisplayAffinity failed error={Marshal.GetLastWin32Error()}");
    }

    /// <summary>
    /// Shows the box on the monitor under the cursor, a third of the way down.
    /// With <paramref name="activate"/> the input takes keyboard focus (the user
    /// is about to type); without it the box only shows the reply, so a prompt
    /// sent by a script or job never steals focus from what the user is doing.
    /// </summary>
    public void ShowAtCursor(bool activate = true)
    {
        PlaceOnCursorMonitor();
        ShowActivated = activate;
        if (!IsVisible) Show();
        if (!activate) return;
        TakeForeground();
        Activate();
        PromptInput.Focus();
        PromptInput.SelectAll();
    }

    private void PlaceOnCursorMonitor()
    {
        if (!GetCursorPos(out var cursor)) return;
        var monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info)) return;

        // Monitor pixels -> WPF device-independent units for that monitor.
        double scale = 1.0;
        if (GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0)
            scale = dpiX / 96.0;

        var work = info.rcWork;
        var widthDip = (work.Right - work.Left) / scale;
        var heightDip = (work.Bottom - work.Top) / scale;
        Left = work.Left / scale + (widthDip - Width) / 2;
        Top = work.Top / scale + heightDip * 0.28;
    }

    private void PromptInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        Placeholder.Visibility = string.IsNullOrEmpty(PromptInput.Text) ? Visibility.Visible : Visibility.Collapsed;

        // "@research ..." is always a task.
        var text = PromptInput.Text;
        if (text.StartsWith('@') && AgentNames.Any(n => text.StartsWith("@" + n + " ", StringComparison.OrdinalIgnoreCase)))
            DoMode.IsChecked = true;
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (Placeholder is null || SpeakReplyCheck is null) return; // during InitializeComponent
        var isTask = DoMode.IsChecked == true;
        var isGuide = GuideMode.IsChecked == true;
        Placeholder.Text = isTask
            ? "A task…" + (AgentNames.Count > 0 ? "    " + string.Join("  ", AgentNames.Select(n => "@" + n)) : "")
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
                Dismiss();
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

    private bool _hidingForMarkup;

    /// <summary>Esc or clicking elsewhere: close, and drop marks made for this question.</summary>
    private void Dismiss()
    {
        Hide();
        SetMarks(null);
        MarksDiscarded?.Invoke();
    }

    /// <summary>Hide while the user draws, without dropping anything.</summary>
    public void HideForMarkup()
    {
        _hidingForMarkup = true;
        Hide();
        _hidingForMarkup = false;
    }

    /// <summary>Shows "Your marks: 2 drawings, 1 box" (or nothing). Marks switch the box to Ask.</summary>
    public void SetMarks(MarkupSummary? marks)
    {
        var has = marks is { IsEmpty: false };
        MarksRow.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        MarksText.Text = has ? "Your marks: " + marks!.Describe() : "";
        if (has) AskMode.IsChecked = true;
    }

    /// <summary>Shows the box in Guide mode (voice "walk me through…" without a goal, tray).</summary>
    public void SelectGuideMode() => GuideMode.IsChecked = true;

    private void Draw_Click(object sender, RoutedEventArgs e) => DrawRequested?.Invoke();

    private void RemoveMarks_Click(object sender, RoutedEventArgs e)
    {
        SetMarks(null);
        MarksDiscarded?.Invoke();
        PromptInput.Focus();
    }

    /// <summary>Hands a task to an agent (also used by the command pipe).</summary>
    public void SubmitTask(string text)
    {
        _turnStartedHere = true;
        _showingTask = true;
        ReplyArea.Visibility = Visibility.Visible;
        TaskSubmitted?.Invoke(text.Trim());
        UpdateStatus();
    }

    /// <summary>Sends a prompt as if typed (also used by the command pipe).</summary>
    public void SubmitText(string text, bool speak)
    {
        _turnStartedHere = true;
        _showingTask = false;
        ReplyArea.Visibility = Visibility.Visible;
        PromptSubmitted?.Invoke(text.Trim(), speak);
        UpdateStatus();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CompanionViewModel.VoiceState) or nameof(CompanionViewModel.LlmModelDisplay)
            or nameof(CompanionViewModel.AgentProgressText) or nameof(CompanionViewModel.IsAgentRunning))
            Dispatcher.InvokeAsync(UpdateStatus);
    }

    private void UpdateStatus()
    {
        StatusText.Text = _showingTask && _viewModel.AgentProgressText is { } progress
            ? progress
            : _viewModel.VoiceState switch
            {
                VoiceState.Processing => "Thinking…",
                VoiceState.Responding => "Speaking…",
                _ => _showingTask ? "Task finished" : _viewModel.LlmModelDisplay,
            };
        StatusText.ToolTip = StatusText.Text;

        // A voice turn started elsewhere shouldn't open this box's reply area.
        if (!_turnStartedHere) ReplyArea.Visibility = Visibility.Collapsed;
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelChanged;
        base.OnClosed(e);
    }

    // -- Win32 --

    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    /// <summary>
    /// Opened from a global key (swallowed, so Windows doesn't count it as input
    /// to Clicky), the box would otherwise appear without keyboard focus.
    /// Briefly sharing the foreground window's input state lets it take focus.
    /// </summary>
    private void TakeForeground()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var foreground = GetForegroundWindow();
        if (foreground == hwnd) return;

        var foregroundThread = GetWindowThreadProcessId(foreground, IntPtr.Zero);
        var ownThread = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != ownThread
            && AttachThreadInput(ownThread, foregroundThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) AttachThreadInput(ownThread, foregroundThread, false);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
