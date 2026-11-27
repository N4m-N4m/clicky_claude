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

    /// <summary>Raised when the user sends a prompt: (text, speakReply).</summary>
    public event Action<string, bool>? PromptSubmitted;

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
            UpdateStatus();
        };
    }

    public PromptBoxWindow(CompanionViewModel viewModel, bool speechAvailable)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        // Without a speech service there is nothing to toggle.
        SpeakReplyCheck.Visibility = speechAvailable ? Visibility.Visible : Visibility.Collapsed;
        SpeakReplyCheck.IsChecked = false;

        _viewModel.PropertyChanged += OnViewModelChanged;
        Deactivated += (_, _) => { if (!IsBusy) Hide(); };
        UpdateStatus();
    }

    private bool IsBusy => _viewModel.VoiceState is VoiceState.Processing or VoiceState.Responding;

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

    private void PromptInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        Placeholder.Visibility = string.IsNullOrEmpty(PromptInput.Text) ? Visibility.Visible : Visibility.Collapsed;

    private void PromptInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Hide();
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
        SubmitText(text, SpeakReplyCheck.IsChecked == true);
    }

    /// <summary>Sends a prompt as if typed (also used by the command pipe).</summary>
    public void SubmitText(string text, bool speak)
    {
        _turnStartedHere = true;
        ReplyArea.Visibility = Visibility.Visible;
        PromptSubmitted?.Invoke(text.Trim(), speak);
        UpdateStatus();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CompanionViewModel.VoiceState) or nameof(CompanionViewModel.LlmModelDisplay))
            Dispatcher.InvokeAsync(UpdateStatus);
    }

    private void UpdateStatus()
    {
        StatusText.Text = _viewModel.VoiceState switch
        {
            VoiceState.Processing => "Thinking…",
            VoiceState.Responding => "Speaking…",
            _ => _viewModel.LlmModelDisplay,
        };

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

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
