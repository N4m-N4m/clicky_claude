using System.Windows;
using System.Windows.Threading;

namespace Clicky.App;

/// <summary>
/// Asks the user to allow one action an agent wants to take (a desktop
/// action through the Clicky MCP server, or a tool Claude Code wants to use).
/// Deny has the initial focus, Esc denies, and no answer within the timeout
/// counts as a denial.
/// </summary>
public partial class ConfirmActionWindow : Window
{
    private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer _timeout;

    /// <summary>Design-time only.</summary>
    public ConfirmActionWindow() : this("Type “hello world” into Notepad", "Requested by agent “desktop-operator” · typeText", TimeSpan.FromMinutes(2))
    {
    }

    public ConfirmActionWindow(string action, string? detail, TimeSpan timeout)
    {
        InitializeComponent();
        ActionText.Text = action;
        DetailText.Text = detail ?? "";
        DetailText.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;

        _timeout = new DispatcherTimer { Interval = timeout };
        _timeout.Tick += (_, _) => Decide(false);
        Loaded += (_, _) =>
        {
            _timeout.Start();
            DenyButton.Focus();
        };
        Closed += (_, _) => _decision.TrySetResult(false);
    }

    /// <summary>Completes with true when the user allowed the action.</summary>
    public Task<bool> Decision => _decision.Task;

    private void Allow_Click(object sender, RoutedEventArgs e) => Decide(true);

    private void Deny_Click(object sender, RoutedEventArgs e) => Decide(false);

    private void Decide(bool allowed)
    {
        _timeout.Stop();
        _decision.TrySetResult(allowed);
        Close();
    }
}
