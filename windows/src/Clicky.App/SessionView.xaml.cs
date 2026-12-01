using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
            : session.Turns.Select((t, i) => new TurnItem(t, new TurnRef(session.Id, i))).Reverse().ToList();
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

    /// <summary>Whether <paramref name="element"/> is part of the turn in progress.</summary>
    public bool IsInLiveTurn(DependencyObject element) =>
        LiveTurn.Visibility == Visibility.Visible && element is Visual v && LiveTurn.IsAncestorOf(v);

    /// <summary>A turn was rated (and later, its comment sent).</summary>
    public event Action<TurnRef, TurnRating, string?>? ReviewSubmitted;

    /// <summary>The user asked to run a recorded guide again.</summary>
    public event Action<TurnRef>? ReplayRequested;

    private void Review_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TurnReview { DataContext: TurnItem item } review) review.Rating = item.Rating;
    }

    private void Review_Submitted(object? sender, TurnReviewEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TurnItem item }) return;
        item.Rating = e.Rating;
        ReviewSubmitted?.Invoke(item.Ref, e.Rating, e.Feedback);
    }

    private void Replay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TurnItem item }) ReplayRequested?.Invoke(item.Ref);
    }

    private void UpdateEmpty()
    {
        var hasTurns = Turns.ItemsSource is System.Collections.ICollection { Count: > 0 };
        EmptyState.Visibility = hasTurns || LiveTurn.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>One recorded turn, shaped for display.</summary>
    public sealed class TurnItem : ICopyItems
    {
        public TurnItem(SessionTurn turn, TurnRef at)
        {
            Ref = at;
            Rating = turn.Rating;
            Prompt = turn.Prompt;
            Reply = turn.Reply;
            Error = turn.Error;
            ModeLabel = turn.Mode switch
            {
                SessionTurnMode.Guide => "Guide",
                SessionTurnMode.Do => "Task",
                _ => null,
            };
            TimeText = turn.At.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
            CanReplay = turn.Mode == SessionTurnMode.Guide;
            Steps = turn.Mode == SessionTurnMode.Guide ? GuideSteps(turn) : Array.Empty<StepItem>();
        }

        public TurnRef Ref { get; }
        public TurnRating? Rating { get; set; }
        public string Prompt { get; }
        public string? Reply { get; }
        public string? Error { get; }
        public bool HasReply => !string.IsNullOrWhiteSpace(Reply);
        public bool HasError => !string.IsNullOrWhiteSpace(Error);

        /// <summary>Questions are the default and carry no tag; guides and tasks say what they were.</summary>
        public string? ModeLabel { get; }
        public bool HasModeLabel => ModeLabel is not null;
        public string TimeText { get; }

        /// <summary>A guide's plan, each step marked done, where it stopped, or not reached.</summary>
        public IReadOnlyList<StepItem> Steps { get; }
        public bool HasSteps => Steps.Count > 0;
        public bool CanReplay { get; }

        public IEnumerable<KeyValuePair<string, string>> CopyItems()
        {
            yield return new("Copy question", Prompt);
            if (HasReply) yield return new("Copy reply", Reply!);
            if (HasSteps)
                yield return new("Copy steps", string.Join(Environment.NewLine, Steps.Select((s, i) => $"{i + 1}. {s.Text}")));
        }

        /// <summary>
        /// The plan with its state: steps before the first unfinished one are done; that one is
        /// where the guide stopped (or is now); the rest weren't reached. Older records have no
        /// plan, only the steps taken.
        /// </summary>
        internal static IReadOnlyList<StepItem> GuideSteps(SessionTurn turn)
        {
            var taken = turn.Details?.Steps ?? Array.Empty<string>();
            const string unfinished = " (not finished)";
            var done = taken.Count(s => !s.EndsWith(unfinished, StringComparison.Ordinal));
            var plan = turn.Details?.Plan is { Count: > 0 } p
                ? p
                : taken.Select(s => s.EndsWith(unfinished, StringComparison.Ordinal) ? s[..^unfinished.Length] : s).ToList();
            var succeeded = turn.Details?.Outcome?.StartsWith("done", StringComparison.Ordinal) == true;

            return plan.Select((text, i) => new StepItem(text,
                succeeded || i < done ? StepState.Done : i == done ? StepState.Current : StepState.NotReached)).ToList();
        }
    }

    public enum StepState { Done, Current, NotReached }

    /// <summary>One step of a guide on the session page.</summary>
    public sealed class StepItem(string text, StepState state)
    {
        public string Text { get; } = text;
        public StepState State { get; } = state;

        /// <summary>A tick for done, a dot where the user is or stopped, nothing for steps not reached.</summary>
        public string Glyph => State switch
        {
            StepState.Done => "✓",
            StepState.Current => "●",
            _ => "",
        };

        public Brush GlyphBrush => Resource(State == StepState.Current ? "Accent" : "TextTertiary");
        public Brush TextBrush => Resource(State switch
        {
            StepState.Current => "TextPrimary",
            StepState.Done => "TextSecondary",
            _ => "TextTertiary",
        });

        private static Brush Resource(string key) =>
            Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }
}
