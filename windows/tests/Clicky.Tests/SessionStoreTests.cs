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
}
