using System.IO;
using Clicky.Companion;
using Xunit;

namespace Clicky.Tests;

public class SessionStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clicky-session-tests", Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private SessionStore NewStore() => new(_root, () => _now);

    private static SessionTurn Ask(string q, string? a = "answer") => new(DateTimeOffset.UtcNow, SessionTurnMode.Ask, q, a);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Review_SavesOnTheTurn_AndAppendsAReviewLineWithWhatHappened()
    {
        var reviews = Path.Combine(_root, "reviews.jsonl");
        var store = new SessionStore(Path.Combine(_root, "s"), () => _now, reviews);
        store.Record(new SessionTurn(_now, SessionTurnMode.Guide, "unwrap the pants", "Guide stopped.",
            Details: new TurnDetails("blender — scene.blend", new[] { "Open the UV editor" }, "not finished", 42)));
        var turn = store.LastRecorded!;
        var changes = 0;
        store.Changed += (_, _) => changes++;

        store.Review(turn, TurnRating.Bad, null);
        store.Review(turn, TurnRating.Bad, "  kept pointing at the wrong leg ");

        Assert.Equal(0, changes); // a refresh would wipe a comment still being typed
        var saved = new SessionStore(Path.Combine(_root, "s"), () => _now, reviews).Load(turn.SessionId)!.Turns[0];
        Assert.Equal(TurnRating.Bad, saved.Rating);
        Assert.Equal("kept pointing at the wrong leg", saved.Feedback);

        var lines = File.ReadAllLines(reviews);
        Assert.Equal(2, lines.Length);
        using var last = System.Text.Json.JsonDocument.Parse(lines[1]);
        var root = last.RootElement;
        Assert.Equal("Bad", root.GetProperty("rating").GetString());
        Assert.Equal("Guide", root.GetProperty("mode").GetString());
        Assert.Equal("unwrap the pants", root.GetProperty("prompt").GetString());
        Assert.Equal("blender — scene.blend", root.GetProperty("details").GetProperty("App").GetString());
        Assert.Equal("Open the UV editor", root.GetProperty("details").GetProperty("Steps")[0].GetString());
    }

    [Fact]
    public void Review_KeepsAnEarlierComment_WhenOnlyTheThumbChanges()
    {
        var store = new SessionStore(Path.Combine(_root, "s"), () => _now, Path.Combine(_root, "r.jsonl"));
        store.Record(Ask("q"));
        var turn = store.LastRecorded!;
        store.Review(turn, TurnRating.Bad, "wrong answer");
        store.Review(turn, TurnRating.Good, null);
        Assert.Equal(TurnRating.Good, store.Get(turn)!.Rating);
        Assert.Equal("wrong answer", store.Get(turn)!.Feedback);
        Assert.Null(store.Review(new TurnRef("gone", 0), TurnRating.Good, null));
    }

    [Fact]
    public void Update_ReplacesATurn_InASessionThatIsNoLongerCurrent()
    {
        var store = NewStore();
        store.Record(new SessionTurn(_now, SessionTurnMode.Guide, "export pdf", null));
        var guide = store.LastRecorded!;
        store.StartNew();
        store.Record(Ask("other"));

        Assert.True(store.Update(guide, t => t with { Reply = "Done." }));
        Assert.Equal("Done.", store.Load(guide.SessionId)!.Turns[0].Reply);
    }

    [Fact]
    public void Recorder_AddsTheAppInFront_AndTheTaskSteps()
    {
        var store = NewStore();
        var vm = new CompanionViewModel();
        using var recorder = new SessionRecorder(vm, store, () => "blender — scene.blend",
            () => new TurnDetails(Steps: new[] { "Using execute blender code" }, Outcome: "Done", Seconds: 12));

        vm.LastPromptText = "count the objects";
        vm.IsAgentRunning = true;
        vm.ResponseText = "5 objects.";
        vm.IsAgentRunning = false;

        var details = store.Current!.Turns[0].Details!;
        Assert.Equal("blender — scene.blend", details.App);
        Assert.Equal(new[] { "Using execute blender code" }, details.Steps);
        Assert.Equal("Done", details.Outcome);
        Assert.Equal(12, details.Seconds);
    }

    [Fact]
    public void NewChat_WritesNothing_UntilTheFirstTurn()
    {
        var store = NewStore();
        store.StartNew();
        Assert.Null(store.Current);
        Assert.Empty(store.List());

        store.Record(Ask("why is my build red?"));
        Assert.Single(store.List());
        Assert.Equal("why is my build red?", store.Current!.Title);
    }

    [Fact]
    public void Turns_GoIntoTheCurrentSession_AndSurviveARestart()
    {
        var store = NewStore();
        store.Record(Ask("first"));
        store.Record(Ask("second"));
        var id = store.Current!.Id;

        var reopened = NewStore();
        Assert.True(reopened.Open(id));
        Assert.Equal(new[] { "first", "second" }, reopened.Current!.Turns.Select(t => t.Prompt));
    }

    [Fact]
    public void List_IsMostRecentlyUsedFirst()
    {
        var store = NewStore();
        store.Record(Ask("older"));
        var older = store.Current!.Id;
        _now = _now.AddMinutes(5);
        store.StartNew();
        store.Record(Ask("newer"));

        // Continuing the older one moves it back to the top.
        _now = _now.AddMinutes(5);
        store.Open(older);
        store.Record(Ask("follow-up"));

        Assert.Equal(new[] { "older", "newer" }, store.List().Select(s => s.Title));
    }

    [Fact]
    public void Title_IsOneLine_CutAtAWord()
    {
        Assert.Equal("why does this fail", SessionStore.MakeTitle("why does\nthis   fail"));
        var title = SessionStore.MakeTitle(string.Join(' ', Enumerable.Repeat("word", 40)));
        Assert.True(title.Length <= SessionStore.TitleLength + 1);
        Assert.EndsWith("word…", title);
    }

    [Theory]
    [InlineData(0, "Today")]
    [InlineData(1, "Yesterday")]
    [InlineData(5, "Previous 7 days")]
    [InlineData(30, "Older")]
    public void DayGroups(int daysAgo, string group)
    {
        Assert.Equal(group, SessionStore.DayGroup(_now.AddDays(-daysAgo), _now));
    }

    [Fact]
    public void ADamagedFile_DoesNotHideTheOthers()
    {
        var store = NewStore();
        store.Record(Ask("kept"));
        File.WriteAllText(Path.Combine(_root, "broken.json"), "{ not json");
        Assert.Single(store.List());
    }

    [Fact]
    public void Delete_RemovesTheFile_AndClearsCurrent()
    {
        var store = NewStore();
        store.Record(Ask("gone soon"));
        store.Delete(store.Current!.Id);
        Assert.Null(store.Current);
        Assert.Empty(store.List());
    }

    [Fact]
    public void Ids_CannotEscapeTheFolder()
    {
        var store = NewStore();
        Assert.Null(store.Load("..\\..\\Windows\\win"));
    }

    [Fact]
    public void Recorder_RecordsATurn_WhenClickyReturnsToIdleAfterThinking()
    {
        var store = NewStore();
        var vm = new CompanionViewModel();
        using var recorder = new SessionRecorder(vm, store);

        vm.VoiceState = VoiceState.Listening;
        vm.VoiceState = VoiceState.Idle; // released without speaking: nothing to record
        Assert.Null(store.Current);

        vm.VoiceState = VoiceState.Processing;
        vm.LastPromptText = "what is this dialog?";
        vm.ResponseText = "It asks whether to save.";
        vm.VoiceState = VoiceState.Responding;
        vm.VoiceState = VoiceState.Idle;

        var turn = Assert.Single(store.Current!.Turns);
        Assert.Equal(SessionTurnMode.Ask, turn.Mode);
        Assert.Equal("It asks whether to save.", turn.Reply);
    }

    [Fact]
    public void Recorder_RecordsTasks_WhenTheAgentStops()
    {
        var store = NewStore();
        var vm = new CompanionViewModel();
        using var recorder = new SessionRecorder(vm, store);

        vm.LastPromptText = "rename the files";
        vm.IsAgentRunning = true;
        vm.ResponseText = "Renamed 12 files.";
        vm.IsAgentRunning = false;

        var turn = Assert.Single(store.Current!.Turns);
        Assert.Equal(SessionTurnMode.Do, turn.Mode);
    }
    [Fact]
    public void Memory_KeepsGuidesAndTasks_SoFollowUpsMakeSense()
    {
        var guide = new SessionTurn(_now, SessionTurnMode.Guide, "show me how to recolour the logo", "Guide stopped.",
            Details: new TurnDetails(Steps: new[] { "Select the logo", "Open Swatches (not finished)" }, Outcome: "not finished, 0 repeated checks",
                Plan: new[] { "Select the logo", "Open Swatches", "Click the title swatch" }, Goal: "Recolour the logo with the title swatch"));
        var text = SessionMemory.ToMessage(guide)!.AssistantText;
        Assert.Contains("Recolour the logo with the title swatch", text);
        Assert.Contains("3. Click the title swatch", text);
        Assert.Contains("steps the user finished: 1", text);

        Assert.Contains("Added the reference", SessionMemory.ToMessage(new SessionTurn(_now, SessionTurnMode.Do, "add it", "Added the reference"))!.AssistantText);
        Assert.Null(SessionMemory.ToMessage(new SessionTurn(_now, SessionTurnMode.Ask, "hello", null)));
    }

    [Fact]
    public void SessionPage_MarksAGuidesStepsDoneStoppedAndNotReached()
    {
        var turn = new SessionTurn(_now, SessionTurnMode.Guide, "recolour", "Guide stopped.",
            Details: new TurnDetails(Steps: new[] { "A", "B (not finished)" }, Outcome: "not finished, 0 repeated checks", Plan: new[] { "A", "B", "C" }));
        var steps = Clicky.App.SessionView.TurnItem.GuideSteps(turn);
        Assert.Equal(new[] { "A", "B", "C" }, steps.Select(s => s.Text));
        Assert.Equal(new[] { Clicky.App.SessionView.StepState.Done, Clicky.App.SessionView.StepState.Current, Clicky.App.SessionView.StepState.NotReached },
            steps.Select(s => s.State));

        // Older records have no plan: the steps taken stand in for it.
        var old = turn with { Details = new TurnDetails(Steps: new[] { "A", "B (not finished)" }) };
        Assert.Equal(new[] { "A", "B" }, Clicky.App.SessionView.TurnItem.GuideSteps(old).Select(s => s.Text));

        var done = turn with { Details = turn.Details! with { Outcome = "done, 0 repeated checks" } };
        Assert.All(Clicky.App.SessionView.TurnItem.GuideSteps(done), s => Assert.Equal(Clicky.App.SessionView.StepState.Done, s.State));
    }

    [Fact]
    public void SessionPage_OffersToCopyTheQuestionReplyAndSteps()
    {
        var item = new Clicky.App.SessionView.TurnItem(new SessionTurn(_now, SessionTurnMode.Guide, "recolour", "Done.",
            Details: new TurnDetails(Plan: new[] { "A", "B" })), new TurnRef("s", 0));
        var copies = item.CopyItems().ToDictionary(c => c.Key, c => c.Value);
        Assert.Equal("recolour", copies["Copy question"]);
        Assert.Equal("Done.", copies["Copy reply"]);
        Assert.Equal("1. A" + Environment.NewLine + "2. B", copies["Copy steps"]);
    }
}
