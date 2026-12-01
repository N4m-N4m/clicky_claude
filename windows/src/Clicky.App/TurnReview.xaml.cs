using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>Arguments of <see cref="TurnReview.SubmittedEvent"/>: the rating, and the comment once sent.</summary>
public sealed class TurnReviewEventArgs(RoutedEvent routedEvent, TurnRating rating, string? feedback)
    : RoutedEventArgs(routedEvent)
{
    public TurnRating Rating { get; } = rating;
    public string? Feedback { get; } = feedback;
}

/// <summary>
/// Thumbs up / down with an optional comment, under a finished turn. One control
/// for every place a turn can be rated: the card, the session page and the guide card.
/// </summary>
public partial class TurnReview : UserControl
{
    /// <summary>Raised when a thumb is picked (no comment yet) and again when a comment is sent.</summary>
    public static readonly RoutedEvent SubmittedEvent = EventManager.RegisterRoutedEvent(
        nameof(Submitted), RoutingStrategy.Bubble, typeof(EventHandler<TurnReviewEventArgs>), typeof(TurnReview));

    public event EventHandler<TurnReviewEventArgs> Submitted
    {
        add => AddHandler(SubmittedEvent, value);
        remove => RemoveHandler(SubmittedEvent, value);
    }

    private TurnRating? _rating;

    public TurnReview()
    {
        InitializeComponent();
    }

    /// <summary>The rating already saved for this turn (a reopened session), or none.</summary>
    public TurnRating? Rating
    {
        get => _rating;
        set
        {
            _rating = value;
            GoodButton.IsChecked = value == TurnRating.Good;
            BadButton.IsChecked = value == TurnRating.Bad;
            FeedbackRow.Visibility = Visibility.Collapsed;
            ThanksText.Visibility = Visibility.Collapsed;
            FeedbackBox.Text = "";
        }
    }

    /// <summary>Design renders: the state right after a thumb was picked, comment box open.</summary>
    internal void OpenFeedback(TurnRating rating) => Pick(rating);

    private void Good_Click(object sender, RoutedEventArgs e) => Pick(TurnRating.Good);
    private void Bad_Click(object sender, RoutedEventArgs e) => Pick(TurnRating.Bad);

    private void Pick(TurnRating rating)
    {
        _rating = rating;
        GoodButton.IsChecked = rating == TurnRating.Good;
        BadButton.IsChecked = rating == TurnRating.Bad;
        ThanksText.Visibility = Visibility.Collapsed;
        // The question follows the rating: a bad one is where the useful detail is.
        FeedbackPlaceholder.Text = rating == TurnRating.Bad ? "What went wrong?" : "What worked well?";
        FeedbackRow.Visibility = Visibility.Visible;
        RaiseEvent(new TurnReviewEventArgs(SubmittedEvent, rating, null));
        FeedbackBox.Focus();
    }

    private void FeedbackBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var empty = string.IsNullOrWhiteSpace(FeedbackBox.Text);
        FeedbackPlaceholder.Visibility = FeedbackBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SendButton.IsEnabled = !empty;
    }

    private void FeedbackBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            Send();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close(thanks: false);
        }
    }

    private void Send_Click(object sender, RoutedEventArgs e) => Send();
    private void Skip_Click(object sender, RoutedEventArgs e) => Close(thanks: false);

    private void Send()
    {
        if (_rating is not { } rating || string.IsNullOrWhiteSpace(FeedbackBox.Text)) return;
        RaiseEvent(new TurnReviewEventArgs(SubmittedEvent, rating, FeedbackBox.Text.Trim()));
        Close(thanks: true);
    }

    private void Close(bool thanks)
    {
        FeedbackRow.Visibility = Visibility.Collapsed;
        FeedbackBox.Text = "";
        ThanksText.Visibility = thanks ? Visibility.Visible : Visibility.Collapsed;
    }
}
