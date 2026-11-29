using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>The current session in the island's panel: the turn in progress, then earlier turns, newest first.</summary>
public partial class SessionView : UserControl
{
    public SessionView()
    {
        InitializeComponent();
    }

    /// <summary>Shows <paramref name="session"/> (null = a new, empty chat).</summary>
    public void ShowSession(ChatSession? session, string talkShortcut)
    {
        TalkShortcut.Text = "Hold " + talkShortcut;
        Turns.ItemsSource = session is null
            ? Array.Empty<TurnItem>()
            : session.Turns.AsEnumerable().Reverse().Select(t => new TurnItem(t)).ToList();
        Scroller.ScrollToTop();
        UpdateEmpty();
    }

    /// <summary>The live turn: shown while Clicky works on it, recorded into the list when done.</summary>
    public void ShowLive(bool running, string? prompt, string? reply, string status)
    {
        LiveTurn.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        LivePrompt.Text = prompt ?? "";
        LiveReply.Text = reply ?? "";
        LiveReply.Visibility = string.IsNullOrWhiteSpace(reply) ? Visibility.Collapsed : Visibility.Visible;
        LiveStatus.Text = status;
        UpdateEmpty();
    }

    private void UpdateEmpty()
    {
        var hasTurns = Turns.ItemsSource is System.Collections.ICollection { Count: > 0 };
        EmptyState.Visibility = hasTurns || LiveTurn.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>One recorded turn, shaped for display.</summary>
    public sealed class TurnItem(SessionTurn turn)
    {
        public string Prompt { get; } = turn.Prompt;
        public string? Reply { get; } = turn.Reply;
        public string? Error { get; } = turn.Error;
        public bool HasReply => !string.IsNullOrWhiteSpace(Reply);
        public bool HasError => !string.IsNullOrWhiteSpace(Error);

        /// <summary>Questions are the default and carry no tag; guides and tasks say what they were.</summary>
        public string? ModeLabel { get; } = turn.Mode switch
        {
            SessionTurnMode.Guide => "Guide",
            SessionTurnMode.Do => "Task",
            _ => null,
        };

        public bool HasModeLabel => ModeLabel is not null;
        public string TimeText { get; } = turn.At.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
    }
}
