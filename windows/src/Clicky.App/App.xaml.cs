using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Clicky.Api;
using Clicky.Audio;
using Clicky.Capture;
using Clicky.Companion;
using Clicky.Hotkey;
using Clicky.Overlay;

namespace Clicky.App;

public partial class App : Application
{
    internal const bool UseRedesignedPointingProtocolByDefault = true;

    private static Mutex? _singleInstanceMutex;
    private TrayIconManager? _trayIconManager;
    private CompanionPanelWindow? _companionPanel;
    private CompanionViewModel? _companionViewModel;
    private GlobalPushToTalkHook? _pushToTalkHook;
    private CompanionManager? _companionManager;
    private OverlayWindowManager? _overlayManager;
    private DispatcherTimer? _permissionPollTimer;
    private AutoUpdateService? _autoUpdateService;
    private DevUpdateService? _devUpdates;
    private IslandWindow? _promptBox;
    private SessionStore? _sessions;
    private SessionRecorder? _sessionRecorder;
    private WhisperLocalTranscriber? _whisper;
    private ClickyCommandChannel? _commandChannel;
    private AgentWorkspace? _agentWorkspace;
    private AppMapper? _appMapper;
    private ClaudeAccountStore? _claudeAccounts;
    private AgentTaskManager? _agentTasks;
    private ClickyCommand? _startupCommand;
    private SettingsStore? _settingsStore;
    private SecretsStore? _secretsStore;
    private PointingSmokeWindow? _pointingSmokeWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ClickyWindows.MicaEnabled = true;

        // Command-line commands (--ask, --prompt "text", --task "text").
        _startupCommand = ClickyCommandChannel.ParseArgs(e.Args);

        // Single-instance guard: if another Clicky is already running, exit immediately.
        _singleInstanceMutex = new Mutex(true, "Global\\ClickyAppSingleInstance", out bool createdNew);
        if (!createdNew && _startupCommand is not null)
        {
            // Hand the command to the running Clicky and quit quietly.
            var error = ClickyCommandChannel.SendAsync(_startupCommand).GetAwaiter().GetResult();
            if (error is not null)
                MessageBox.Show(error, "Clicky Claude", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown();
            return;
        }

        if (!createdNew)
        {
            MessageBox.Show(
                "Clicky Claude is already running.",
                "Clicky Claude",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // Initialize settings and secrets stores under %APPDATA%\Clicky.
        _settingsStore = new SettingsStore();
        _secretsStore = new SecretsStore();

        // Dev-mode: seed secrets from environment variables so developers
        // don't have to re-enter keys after every rebuild/wipe.
        SeedSecretsFromEnvironment(_secretsStore);

        // Migrate US-014 registry values to SettingsStore on first run.
        MigrateRegistrySettings(_settingsStore);

        // ViewModel that the panel binds to.
        _companionViewModel = new CompanionViewModel();

        // Load onboarding state from SettingsStore (migrated from registry above).
        _companionViewModel.HasCompletedOnboarding = _settingsStore.OnboardingComplete;
        _companionViewModel.GamerModeEnabled = _settingsStore.GamerModeEnabled;

        // The island is the app's one surface (pill, card, panel); it lives as long as the app.
        CreateIsland();

        ClickyWindows.ExcludeAllFromCapture();
        // An app's knowledge folder goes with questions asked while that app is in front.
        KnowledgeContextProvider.CurrentApp = () => ClickyWindows.WorkingWindow()?.Process;
        try { new AppProfiles().MigrateLayout(); } catch (System.Exception ex) { DebugLog.Write("[MAP] layout move failed", ex); }

        // Right-click any Clicky window to file a report for AI development tools.
        new ReportService(new IssueReportStore(), ReportAppState, ReportRecentTurns,
            (title, path) => _trayIconManager?.ShowNotification("Report saved and copied",
                title + "\n" + System.IO.Path.GetFileName(path), isError: false)).Install();

        // First run: the panel opens on Settings as a welcome. Saving finishes setup and
        // starts the rest of the app; closing it quits, so the app is never half set up.
        if (!HasRequiredKeys(_secretsStore, _settingsStore) || !_settingsStore.OnboardingComplete)
        {
            void OnFirstRunSaved(object? sender, System.EventArgs args)
            {
                _promptBox!.SettingsSaved -= OnFirstRunSaved;
                _promptBox.FirstRunClosed -= OnFirstRunClosed;
                _settingsStore!.OnboardingComplete = true;
                _companionViewModel!.HasCompletedOnboarding = true;
                ClickyAnalytics.TrackOnboardingCompleted();
                InitializeApp(openPanel: false);
            }
            void OnFirstRunClosed(object? sender, System.EventArgs args) => Shutdown();

            _promptBox!.SettingsSaved += OnFirstRunSaved;
            _promptBox.FirstRunClosed += OnFirstRunClosed;
            _promptBox.OpenFirstRun();
            return;
        }

        // All required keys are present — proceed with full app initialization.
        InitializeApp(openPanel: true);
    }

    /// <summary>
    /// Full app initialization: tray icon, overlay, companion manager, permissions, auto-update.
    /// Called after keys are confirmed to be present (either from prior launch or first-run setup).
    /// </summary>
    private void InitializeApp(bool openPanel)
    {
        _promptBox!.SettingsSaved += OnSettingsWindowSaved;

        _companionPanel = new CompanionPanelWindow(_companionViewModel!);

        // Set up system tray icon with menu and left-click event.
        _trayIconManager = new TrayIconManager();
        _trayIconManager.TrayIconClicked += OnTrayIconClicked;
        _trayIconManager.AskRequested += (_, _) => ShowPromptBox();
        _trayIconManager.MarkScreenRequested += (_, _) => StartMarkup(fromPromptBox: false);
        _trayIconManager.GuideRequested += (_, _) =>
        {
            ShowPromptBox();
            _promptBox?.SelectGuideMode();
        };
        _trayIconManager.StopTasksRequested += (_, _) =>
        {
            var stopped = _agentTasks?.StopAll() ?? 0;
            _trayIconManager?.ShowNotification("Clicky Claude", stopped == 0 ? "No task is running." : $"Stopped {stopped} task(s).");
        };

        // Agent tasks ("Do" mode, voice "task ...", --task): one claude -p per task.
        _agentWorkspace = new AgentWorkspace
        {
            // The user's Claude skills (Settings → Skills): turned-off ones never reach a task.
            EnabledSkills = () =>
            {
                var off = new HashSet<string>(_settingsStore?.DisabledSkills ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
                return ClaudeSkills.Discover().Where(s => !off.Contains(s.Name)).ToList();
            },
            AskBeforeUsingSkills = () => _settingsStore?.AskBeforeUsingSkills != false,
        };
        _agentWorkspace.Prepare();
        _agentTasks = new AgentTaskManager(
            new AgentTaskRunner(),
            _agentWorkspace,
            _companionViewModel!,
            action => Dispatcher.InvokeAsync(action),
            () => _settingsStore!.AgentModel);
        _agentTasks.TaskFinished += OnAgentTaskFinished;
        // The first guide in an app maps it once (read-only agent) into knowledge\apps.
        _appMapper = new AppMapper(new AgentTaskRunner(), _agentWorkspace, () => _settingsStore!.AgentModel);
        _trayIconManager.TaskResultsRequested += (_, _) =>
        {
            Directory.CreateDirectory(_agentWorkspace.ResultsDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_agentWorkspace.ResultsDirectory) { UseShellExecute = true });
        };
        _trayIconManager.SettingsClicked += OnSettingsClicked;
        _trayIconManager.ModelSelected += OnModelSelected;
        _trayIconManager.OverlayTestRequested += OnOverlayTestRequested;
        _trayIconManager.DesktopSmokeTestRequested += OnDesktopSmokeTestRequested;
        _trayIconManager.ProviderTimingDiagnosticsRequested += OnProviderTimingDiagnosticsRequested;
        _trayIconManager.CheckForUpdatesRequested += (_, _) =>
        {
            if (_devUpdates is not null) _ = _devUpdates.CheckAsync(userAsked: true);
            else _trayIconManager?.ShowNotification("Clicky update",
                "Updates from git work when Clicky runs from dist\\Clicky in its checkout (publish-dev.ps1) and \"devAutoUpdate\" is on in settings.json.");
        };

        // Register for auto-start on first launch (mirrors SMAppService.mainApp.register).
        AutoStartRegistration.EnsureRegistered();

        // Configure PostHog analytics (mirrors ClickyAnalytics.configure() in Mac).
        ClickyAnalytics.Configure();
        ClickyAnalytics.TrackAppOpened();

        // Probe the Windows 10/11 microphone privacy gate in the background.
        _ = ProbeMicrophonePermissionAsync();

        // Probe screen capture availability.
        _ = ProbeScreenCapturePermissionAsync();

        // Start a permission polling timer (mirrors Mac's 1.5s timer) so the
        // panel updates in real time as the user grants permissions in Settings.
        _permissionPollTimer = new DispatcherTimer
        {
            Interval = System.TimeSpan.FromSeconds(1.5),
        };
        _permissionPollTimer.Tick += OnPermissionPollTick;
        _permissionPollTimer.Start();

        // Open the panel on launch (it was the main window before). The tray icon
        // reopens it later. After the first-run welcome the panel is already open.
        if (openPanel)
            Dispatcher.InvokeAsync(() => _promptBox?.OpenPanel(PanelPage.Chat), DispatcherPriority.Loaded);

        // Install the global push-to-talk hook on the dispatcher thread.
        _companionViewModel!.PushToTalkShortcut = _settingsStore!.PushToTalkChord;
        _trayIconManager?.SetTalkChord(_settingsStore.PushToTalkChord.DisplayName());
        _pushToTalkHook = new GlobalPushToTalkHook(_companionViewModel!.PushToTalkShortcut)
        {
            RightWinOpensPrompt = _settingsStore!.RightWinOpensPrompt,
        };
        _pushToTalkHook.Start();

        // Create transparent overlay windows for each monitor (US-011).
        _overlayManager = new OverlayWindowManager();
        _overlayManager.Logger = DebugLog.Write;
        _overlayManager.Start();
        _overlayManager.GamerModeEnabled = _settingsStore!.GamerModeEnabled;

        // The follower shows the turn: ripples while listening, Claude's spark
        // spinner while thinking, a speech pulse while answering.
        _companionViewModel!.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CompanionViewModel.VoiceState))
                Dispatcher.InvokeAsync(() =>
                    _overlayManager?.SetCursorState(ToCursorState(_companionViewModel.VoiceState)));
            else if (e.PropertyName == nameof(CompanionViewModel.InputLevel))
                Dispatcher.InvokeAsync(() =>
                    _overlayManager?.SetInputLevel(_companionViewModel.InputLevel), DispatcherPriority.Render);
        };

        // Build and start the CompanionManager with current keys/config.
        BuildAndStartCompanionManager();

        // Listen for commands from other launches, launchers and scheduled jobs.
        _commandChannel = ClickyCommandChannel.WithReplies(HandleCommandReplyAsync);
        _commandChannel.Start();
        if (_startupCommand is { } startupCommand)
            Dispatcher.InvokeAsync(() => HandleCommandAsync(startupCommand), DispatcherPriority.ApplicationIdle);

        if (IslandDemo.Requested)
            _ = IslandDemo.RunAsync(_companionViewModel!, Dispatcher, _overlayManager);

        // Set the initial model display name on the ViewModel.
        _companionViewModel!.LlmModelDisplay = GetModelDisplayName(
            _settingsStore!.LlmProvider, _settingsStore.LlmModel);

        // Populate the tray Model submenu.
        RefreshModelMenu();

        // Dev mode (the default for now): a published build in the git checkout pulls
        // upstream commits and rebuilds + restarts itself when Clicky is idle.
        if (_settingsStore.DevAutoUpdate)
        {
            _devUpdates = DevUpdateService.TryStart(
                isIdle: () => Dispatcher.Invoke(IsIdleForUpdate),
                notify: (title, message, isError) => Dispatcher.BeginInvoke(() =>
                    _trayIconManager?.ShowNotification(title, message, isError)));
        }

        // WinSparkle auto-update is off unless an update feed is configured with
        // CLICKY_APPCAST_URL. The upstream feed belongs to another build, so a
        // local build never checks it by default.
        var appcastUrl = Environment.GetEnvironmentVariable("CLICKY_APPCAST_URL");
        if (!string.IsNullOrWhiteSpace(appcastUrl))
        {
            _autoUpdateService = new AutoUpdateService();
            _autoUpdateService.Initialize(appcastUrl);
        }
    }

    /// <summary>Nothing would be cut off by a restart: no turn, guide or agent task running.</summary>
    private bool IsIdleForUpdate() =>
        _companionViewModel?.VoiceState is null or VoiceState.Idle
        && _guide is not { IsRunning: true }
        && _agentTasks is not { AnyRunning: true };

    /// <summary>
    /// Constructs an ILlmClient + audio clients from the current SecretsStore/SettingsStore
    /// state, creates a CompanionManager, wires up error handling, and starts it.
    /// </summary>
    private void BuildAndStartCompanionManager()
    {
        // Dispose old manager if rebuilding after a settings change.
        if (_companionManager is not null)
        {
            _companionManager.OpenSettingsRequested -= OnPipelineKeyError;
            _companionManager.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
            _companionManager = null;
        }

        var llmClient = BuildLlmClient();
        var transcriber = BuildTranscriber();
        var ttsClient = BuildTtsClient();

        _companionManager = new CompanionManager(
            _companionViewModel!,
            _pushToTalkHook!,
            llmClient,
            transcriber,
            ttsClient,
            Dispatcher,
            _overlayManager,
            microphoneDeviceId: _settingsStore!.MicrophoneDeviceId,
            prepareForCaptureAsync: HideClickyUiForCaptureAsync,
            llmProvider: _settingsStore.LlmProvider,
            llmModel: _settingsStore.LlmModel,
            useRedesignedPointingProtocol: UseRedesignedPointingProtocolByDefault,
            voiceInputAvailable: SpeechInputEngine != SpeechServices.Off,
            speechOutputAvailable: ttsClient is not NullSpeechSynthesizer);
        _companionManager.OpenSettingsRequested += OnPipelineKeyError;
        _companionManager.TypedPromptRequested += (_, _) => ShowPromptBox();
        _companionManager.AgentTaskRequested += task => Dispatcher.InvokeAsync(() => StartAgentTask(task.Goal, activate: false));
        _companionManager.GuideRequested += guide => Dispatcher.InvokeAsync(() => StartGuide(guide.Goal, guide.Speak, guide.Prompt, intro: guide.Intro));
        _companionManager.MarkupRequested += (_, _) => StartMarkup(fromPromptBox: false);
        _companionManager.Start();

        // The island outlives the manager (it may be showing Settings right now);
        // only what depends on the new configuration is updated.
        _promptBox!.SpeechAvailable = _companionManager.SpeechOutputAvailable;
        _promptBox.AgentNames = _agentWorkspace?.AgentNames() ?? Array.Empty<string>();

        // A rebuilt manager starts with no memory: give it the current session back.
        RestoreConversation();
    }

    /// <summary>
    /// Several Claude sign-ins: every claude process uses the first account that isn't
    /// resting after a usage limit; hitting a limit moves to the next and retries the request.
    /// </summary>
    private void SetUpClaudeAccounts()
    {
        _claudeAccounts = new ClaudeAccountStore();
        ClaudeCodeAccounts.ConfigDirectory = _claudeAccounts.CurrentConfigDirectory;
        ClaudeCodeAccounts.SwitchAfterLimit = _claudeAccounts.MarkLimited;
        _claudeAccounts.Switched += (from, to) => Dispatcher.InvokeAsync(() =>
            _trayIconManager?.ShowNotification("Switched Claude account",
                $"{from.Email ?? "Your first account"} reached its usage limit, so Clicky now uses {to.Email ?? "your next account"}."));
    }

    /// <summary>Creates the island once, with its sessions; it is never rebuilt.</summary>
    private void CreateIsland()
    {
        SetUpClaudeAccounts();
        _sessions = new SessionStore();
        _sessionRecorder = new SessionRecorder(_companionViewModel!, _sessions, ClickyWindows.WorkingApp, CurrentTaskDetails,
            () => _companionManager?.ChatUsage ?? TurnUsage.None);
        _sessions.CurrentSwitched += (_, _) => OnCurrentSessionSwitched();
        // Guides and tasks finish after their turn is recorded: Claude's memory picks
        // up how they ended, so "continue this guide" or "do the rest" makes sense.
        _sessions.Changed += (_, _) =>
        {
            if (_companionViewModel?.VoiceState == VoiceState.Idle) RestoreConversation();
        };

        _promptBox = new IslandWindow(_companionViewModel!, speechAvailable: HasSpeechOutput(_secretsStore!))
        {
            Sessions = _sessions,
            ClaudeAccounts = _claudeAccounts,
            ClaudeAccountSignIn = new ClaudeAccountSignIn(_claudeAccounts!),
            SettingsFactory = () => new SettingsViewModel(_secretsStore!, _settingsStore!),
        };
        _promptBox.PromptSubmitted += (text, speak) =>
            _companionManager?.SubmitTypedPrompt(text, speak, _markup is { IsDrawing: false } m && !m.Summary.IsEmpty ? m.Summary : null);
        _promptBox.GuideSubmitted += (goal, speak) => StartGuide(goal, speak);
        _promptBox.ReplayGuideRequested += turn => ReplayGuide(turn);
        // Try again on a failed turn: the same words, asked the same way.
        _promptBox.RetryRequested += turn =>
        {
            DebugLog.Write($"[RETRY] mode={turn.Mode} chars={turn.Prompt.Length}");
            if (turn.Mode == SessionTurnMode.Do) StartAgentTask(turn.Prompt, activate: false);
            else _promptBox.SubmitText(turn.Prompt, _promptBox.SpeakReplies);
        };
        // Stop: the running task, or the reply Clicky is thinking about or speaking.
        _promptBox.StopRequested += task =>
        {
            if (task) _agentTasks?.StopAll();
            else _companionManager?.StopCurrentTurn();
        };
        _promptBox.DrawRequested += () => StartMarkup(fromPromptBox: true);
        _promptBox.MarksDiscarded += () => _markup?.Clear();
        // Tasks the user starts show their plan for approval before anything changes.
        _promptBox.TaskSubmitted += text => _agentTasks?.Start(text, requirePlan: !_nextTaskUnattended);
        _promptBox.KnowledgePage.ShareRepository = () => _settingsStore?.KnowledgeShareRepo ?? "";
        SyncSharedKnowledge();
    }

    private string? _syncedRepository;

    /// <summary>
    /// Gets what others shared about apps (Settings → Sharing) in the background: at startup and
    /// when the repository changes. Never blocks or fails the app; the result goes to the log.
    /// </summary>
    private void SyncSharedKnowledge()
    {
        var repo = _settingsStore?.KnowledgeShareRepo ?? "";
        if (repo.Length == 0 || repo == _syncedRepository) return;
        _syncedRepository = repo;
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await new SharedKnowledge().SyncAsync(repo).ConfigureAwait(false);
                DebugLog.Write("[SHARE] " + result);
                await Dispatcher.InvokeAsync(() => _promptBox?.KnowledgePage.Refresh());
            }
            catch (Exception ex) { DebugLog.Write("[SHARE] sync failed", ex); }
        });
    }

    /// <summary>New chat or a reopened session: Claude's memory and the card follow it.</summary>
    private void OnCurrentSessionSwitched()
    {
        RestoreConversation();
        if (_companionViewModel is null || _companionViewModel.VoiceState != VoiceState.Idle) return;
        var last = _sessions?.Current?.Turns.LastOrDefault();
        _companionViewModel.LastPromptText = last?.Prompt;
        _companionViewModel.ResponseText = last?.Reply;
        _companionViewModel.ClearError();
    }

    private void RestoreConversation()
    {
        var turns = _sessions?.Current?.Turns ?? new List<SessionTurn>();
        _companionManager?.ReplaceConversation(turns
            .Select(t => SessionMemory.ToMessage(t))
            .OfType<Message>());
    }

    /// <summary>A plan's reply names the skills the user approved; every other command answers with an error or none.</summary>
    private async Task<ClickyReply> HandleCommandReplyAsync(ClickyCommand command) =>
        command.Command == ClickyCommandChannel.Plan
            ? await ConfirmPlanAsync(command).ConfigureAwait(false)
            : new ClickyReply(await HandleCommandAsync(command).ConfigureAwait(false));

    /// <summary>Runs a command from <see cref="ClickyCommandChannel"/>. Returns null or an error.</summary>
    private async Task<string?> HandleCommandAsync(ClickyCommand command)
    {
        if (command.Command == ClickyCommandChannel.Confirm)
            return await ConfirmActionAsync(command).ConfigureAwait(false);
        if (command.Command == ClickyCommandChannel.Plan)
            return (await ConfirmPlanAsync(command).ConfigureAwait(false)).Error;

        return await Dispatcher.InvokeAsync<string?>(() =>
        {
            DebugLog.Write($"[CMD] {command.Command} chars={command.Text?.Length ?? 0}");
            switch (command.Command)
            {
                case ClickyCommandChannel.Ask:
                    ShowPromptBox();
                    return null;
                case ClickyCommandChannel.Prompt when !string.IsNullOrWhiteSpace(command.Text):
                    ShowPromptBox(activate: false);
                    _promptBox?.SubmitText(command.Text!, command.Speak);
                    return null;
                case ClickyCommandChannel.Task when !string.IsNullOrWhiteSpace(command.Text):
                    // --task comes from scripts and scheduled runs: nobody may be there to approve a plan.
                    StartAgentTask(command.Text!, activate: false, attended: false);
                    return null;
                case ClickyCommandChannel.Mark:
                    StartMarkup(fromPromptBox: false);
                    return null;
                case ClickyCommandChannel.Guide when !string.IsNullOrWhiteSpace(command.Text):
                    StartGuide(command.Text!, command.Speak);
                    return null;
                default:
                    return $"unknown command '{command.Command}'";
            }
        }).Task.ConfigureAwait(false);
    }

    /// <summary>Shows the Allow/Deny window; returns null when allowed, otherwise the reason.</summary>
    private async Task<string?> ConfirmActionAsync(ClickyCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Text))
            return "nothing to confirm";

        var decision = await Dispatcher.InvokeAsync(() =>
        {
            var window = new ConfirmActionWindow(command.Text!, command.Detail, TimeSpan.FromMinutes(2));
            window.Show();
            return window.Decision;
        }).Task.Unwrap().ConfigureAwait(false);

        DebugLog.Write($"[CMD] confirm decision={(decision ? "allowed" : "denied")}");
        return decision ? null : "denied by the user";
    }

    /// <summary>
    /// Shows an agent's plan with Start task / Not now. When the plan names the user's skills and
    /// Settings say to ask first, each is a tick box; the reply lists the ones left ticked.
    /// </summary>
    private async Task<ClickyReply> ConfirmPlanAsync(ClickyCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Text) || string.IsNullOrWhiteSpace(command.Detail))
            return new ClickyReply("a plan needs a summary and its steps");

        var named = (command.Skills ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var askSkills = named.Count > 0 && _settingsStore?.AskBeforeUsingSkills != false;
        var catalog = ClaudeSkills.Discover();
        var choices = askSkills
            ? named.Select(n => new SkillChoice(n, catalog.FirstOrDefault(c => c.Name.Equals(n, StringComparison.OrdinalIgnoreCase))?.Description)).ToList()
            : new List<SkillChoice>();

        var (started, approved) = await Dispatcher.InvokeAsync(() =>
        {
            var window = ConfirmActionWindow.ForPlan(command.Text!, command.Detail!, TimeSpan.FromMinutes(10), choices);
            window.Show();
            return window.PlanDecision;
        }).Task.Unwrap().ConfigureAwait(false);

        DebugLog.Write($"[CMD] plan decision={(started ? "started" : "declined")} skills={named.Count} approved={approved.Count}");
        if (!started) return new ClickyReply("the user did not start this plan");
        return named.Count == 0 ? ClickyReply.Ok : new ClickyReply(null, askSkills ? approved : named);
    }

    // ---- Markup (draw / select on screen) ----

    private MarkupController? _markup;
    private bool _markupFromPromptBox;

    private MarkupController Markup => _markup ??= CreateMarkup();

    private MarkupController CreateMarkup()
    {
        var markup = new MarkupController(() => _overlayManager?.Overlays
            .Select(o => (o.MonitorBounds, o.DpiScaleX, o.DpiScaleY)).ToList()
            ?? new List<(System.Drawing.Rectangle, double, double)>());
        markup.Finished += summary =>
        {
            ShowPromptBox();
            _promptBox?.SetMarks(summary);
        };
        markup.Cancelled += () =>
        {
            _promptBox?.SetMarks(null);
            if (_markupFromPromptBox) ShowPromptBox();
        };
        return markup;
    }

    /// <summary>AltGr + Right Win, the prompt box's Draw, or tray "Mark screen…".</summary>
    private void StartMarkup(bool fromPromptBox)
    {
        if (_guide is { IsRunning: true }) return; // a guide is watching the user's clicks
        _markupFromPromptBox = fromPromptBox;
        _promptBox?.HideForMarkup();
        Markup.Begin();
    }

    // ---- Guides ----

    private GuideController? _guide;

    /// <summary>Clicky's state outside any one window, for right-click reports.</summary>
    private IEnumerable<KeyValuePair<string, string>> ReportAppState()
    {
        var vm = _companionViewModel;
        if (vm is null) yield break;
        yield return new("Voice state", vm.VoiceState.ToString());
        yield return new("Model", vm.LlmModelDisplay ?? "?");
        if (vm.LastPromptText is { Length: > 0 } prompt) yield return new("Last prompt", prompt);
        if (vm.ResponseText is { Length: > 0 } reply) yield return new("Reply shown", reply.Length > 600 ? reply[..599] + "…" : reply);
        if (vm.LastError is { Length: > 0 } error) yield return new("Error shown", error);
        if (vm.IsAgentRunning) yield return new("Task running", vm.AgentProgressText ?? "yes");
        if (_guide is { IsRunning: true }) yield return new("Guide", "running");
    }

    /// <summary>The current session's last turns, for right-click reports.</summary>
    private IReadOnlyList<SessionTurn> ReportRecentTurns() =>
        _sessions?.Current?.Turns.TakeLast(4).ToList() ?? new List<SessionTurn>();

    /// <summary>The steps and outcome of the task that just ended, for its session turn.</summary>
    private TurnDetails? CurrentTaskDetails() =>
        _agentTasks?.Current is { } task
            ? new TurnDetails(Steps: task.Steps.ToList(), Outcome: task.Status.ToString(),
                Seconds: System.Math.Round(task.Duration.TotalSeconds, 1), Usage: task.Usage)
            : null;

    /// <summary>Runs a guide from the session page again, from its recorded plan.</summary>
    private void ReplayGuide(TurnRef at)
    {
        if (_sessions?.Get(at) is not { Mode: SessionTurnMode.Guide } turn) return;
        var goal = turn.Details?.Goal ?? turn.Prompt;
        StartGuide(goal, _companionManager?.SpeechOutputAvailable == true && _promptBox?.SpeakReplies == true,
            prompt: "Replay: " + turn.Prompt, plan: turn.Details?.Plan);
    }

    /// <summary>
    /// Starts a step-by-step guide; a running one is stopped first (so its turn
    /// records how far it got). <paramref name="prompt"/> is what the user said, when
    /// the chat handed the turn over; <paramref name="plan"/> replays an earlier plan.
    /// </summary>
    private void StartGuide(string goal, bool speak, string? prompt = null, IReadOnlyList<string>? plan = null, string? intro = null)
    {
        _guide?.Stop();
        _guide?.Dispose();
        var window = ClickyWindows.WorkingWindow();
        var app = ClickyWindows.WorkingApp();
        var started = System.DateTimeOffset.Now;
        TurnRef? turn = null;
        try
        {
            _sessions?.Record(new SessionTurn(started, SessionTurnMode.Guide, prompt ?? goal, null,
                Details: new TurnDetails(App: app, Plan: plan, Goal: goal)));
            turn = _sessions?.LastRecorded;
        }
        catch (System.IO.IOException) { /* history must never block a guide */ }
        _promptBox?.HideForMarkup();
        _markup?.Clear();
        _promptBox?.SetMarks(null);

        // The voice is ready whenever speech is set up, so the card's unmute works even when the
        // guide starts silent (Speak reply off).
        var voice = _companionManager?.SpeechOutputAvailable == true ? BuildTtsClient() : new NullSpeechSynthesizer();
        var guide = new GuideController(goal, BuildLlmClient(), BuildFastLlmClient(GuideProtocol.CheckerPrompt),
            voice, _overlayManager, Dispatcher, plan,
            learnApp: window is null || _appMapper is null ? null
                : (status, ct) => _appMapper.NotesForAsync(window.Process, window.Title, status, ct), muted: !speak,
            research: window is null || _appMapper is null ? null
                : (failed, status, ct) => _appMapper.ResearchAsync(window.Process, goal, failed, ResearchFolders(window.Process), status, ct))
        {
            Intro = intro,
        };
        guide.Closed += () => { if (_guide == guide) _guide = null; };
        // The card's expand button: the guide's session in the panel (its steps, their state, usage).
        guide.ExpandRequested += () =>
        {
            if (turn is not null && _sessions is not null && _sessions.Current?.Id != turn.SessionId)
                _sessions.Open(turn.SessionId);
            _promptBox?.OpenPanel(PanelPage.Chat);
        };
        // The plan shows on the session page as soon as it is written (and when revised).
        guide.PlanChanged += steps => Dispatcher.InvokeAsync(() =>
        {
            if (turn is null || _sessions is null) return;
            try { _sessions.Update(turn, t => t with { Details = (t.Details ?? new TurnDetails()) with { Plan = steps } }); }
            catch (System.IO.IOException) { }
        });
        // When it ends, the turn gets what happened: the steps, how it ended, and
        // the guide card offers the same rate row as the island.
        guide.Ended += outcome => Dispatcher.InvokeAsync(() =>
        {
            if (turn is null || _sessions is null) return;
            try
            {
                _sessions.Update(turn, t => t with
                {
                    Reply = outcome.Message,
                    Details = new TurnDetails(app, outcome.Steps,
                        (outcome.Success ? "done" : "not finished") + $", {outcome.Retries} repeated checks",
                        System.Math.Round((System.DateTimeOffset.Now - started).TotalSeconds, 1),
                        outcome.Plan, goal, outcome.Problems,
                        PlanningUsage: outcome.PlanningUsage, CheckingUsage: outcome.CheckingUsage),
                });
            }
            catch (System.IO.IOException) { }
            // The app's folder learns how it went, so the next guide there starts from it.
            // A guide stopped before anything happened teaches nothing.
            if (window is not null && (outcome.Steps.Count > 0 || outcome.Problems is { Count: > 0 }))
            {
                try { (_appMapper?.Profiles ?? new AppProfiles()).AddGuide(window.Process, goal, outcome.Success, outcome.Steps, outcome.Problems, started); }
                catch (System.Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
                { DebugLog.Write("[GUIDE] could not save the guide to the app's notes", ex); }
            }
        });
        guide.Reviewed += (rating, feedback) =>
        {
            if (turn is null) return;
            try
            {
                _sessions?.Review(turn, rating, feedback);
                DebugLog.Write($"[REVIEW] session={turn.SessionId} turn={turn.Index} rating={rating} feedbackChars={feedback?.Length ?? 0}");
            }
            catch (System.IO.IOException ex) { DebugLog.Write("[REVIEW] could not save", ex); }
        };
        _guide = guide;
        guide.Start();
    }

    /// <summary>
    /// Folders a guide's research may read besides Clicky's own: the user's app settings folders
    /// (where add-ons and plugins live, e.g. Blender's scriptsddons) and the app's install folder.
    /// The research agent is read-only (look, read, search).
    /// </summary>
    private static IReadOnlyList<string> ResearchFolders(string process)
    {
        var folders = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        };
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(process))
            {
                using (p)
                {
                    if (p.MainModule?.FileName is { } exe && Path.GetDirectoryName(exe) is { } dir && !folders.Contains(dir))
                        folders.Add(dir);
                }
                break;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        return folders;
    }

    /// <summary>Starts an agent task and shows its progress in the prompt box.</summary>
    private void StartAgentTask(string text, bool activate, bool attended = true)
    {
        ShowPromptBox(activate);
        _nextTaskUnattended = !attended;
        try { _promptBox?.SubmitTask(text); }
        finally { _nextTaskUnattended = false; }
    }

    /// <summary>
    /// Set around <see cref="IslandWindow.SubmitTask"/> (which raises TaskSubmitted at once) for
    /// tasks started by scripts or the scheduler: they run without asking for plan approval.
    /// </summary>
    private bool _nextTaskUnattended;

    private void OnAgentTaskFinished(AgentTaskRecord task)
    {
        Dispatcher.InvokeAsync(() =>
        {
            var firstLine = (task.Result ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (firstLine.Length > 180) firstLine = firstLine[..179] + "…";
            var title = task.Status switch
            {
                AgentTaskStatus.Done => "Task done",
                AgentTaskStatus.Stopped => "Task stopped",
                _ => "Task failed",
            };
            _trayIconManager?.ShowNotification(title, firstLine, isError: task.Status == AgentTaskStatus.Failed);
        });
    }

    /// <summary>Opens the typed-prompt box (Ctrl+Alt+Space or tray "Ask…").</summary>
    private void ShowPromptBox(bool activate = true)
    {
        if (_promptBox is null) return;
        _companionPanel?.Hide();
        _promptBox.ShowAtCursor(activate);
    }

    private async Task HideClickyUiForCaptureAsync()
    {
        await Dispatcher.InvokeAsync(() =>
        {
            var hidAny = false;

            if (_companionPanel?.Visibility == Visibility.Visible)
            {
                _companionPanel.Hide();
                hidAny = true;
            }

            _trayIconManager?.HideOpenPopups();

            if (hidAny)
            {
                DebugLog.Write("[POINT] capture-prep: hid visible Clicky companion panel before screenshot");
            }
        });
    }

    /// <summary>
    /// The quick model of the same provider (Haiku for Claude), for frequent small
    /// calls such as a guide's step checks. Started warm with its system prompt.
    /// </summary>
    private ILlmClient BuildFastLlmClient(string systemPrompt)
    {
        NormalizeProviderSettings();
        var model = LlmProviderCatalog.FastModel(_settingsStore!.LlmProvider);
        return _settingsStore.LlmProvider switch
        {
            LlmProviderCatalog.Codex => new CodexAppServerClient(model: model),
            _ => new ClaudeCodeClient(model: model, warmUpSystemPrompt: systemPrompt),
        };
    }

    private ILlmClient BuildLlmClient()
    {
        NormalizeProviderSettings();
        return _settingsStore!.LlmProvider switch
        {
            LlmProviderCatalog.Codex => new CodexAppServerClient(model: _settingsStore.LlmModel),
            _ => new ClaudeCodeClient(model: _settingsStore.LlmModel),
        };
    }

    private string SpeechInputEngine =>
        SpeechServices.ResolveInput(_settingsStore!.SpeechInput, HasVoiceInput(_secretsStore!));

    private string SpeechOutputEngine =>
        SpeechServices.ResolveOutput(_settingsStore!.SpeechOutput, HasSpeechOutput(_secretsStore!));

    private ISpeechTranscriber BuildTranscriber()
    {
        if (SpeechInputEngine == SpeechServices.AssemblyAi)
            return new AssemblyAiStreamingTranscriber(_secretsStore!.Read(SecretsStore.AssemblyAiApiKey) ?? "");

        // Local Whisper (also the placeholder when voice input is off; it is never started then).
        _whisper ??= new WhisperLocalTranscriber(Environment.GetEnvironmentVariable("CLICKY_WHISPER_MODEL"));
        if (SpeechInputEngine == SpeechServices.LocalWhisper && !_whisper.IsModelReady)
            _ = DownloadWhisperModelAsync(_whisper);
        return _whisper;
    }

    private async Task DownloadWhisperModelAsync(WhisperLocalTranscriber whisper)
    {
        DebugLog.Write($"[VOICE] downloading local speech model to {whisper.ModelPath}");
        try
        {
            await whisper.EnsureModelAsync().ConfigureAwait(false);
            DebugLog.Write("[VOICE] local speech model ready");
            await Dispatcher.InvokeAsync(() =>
                _trayIconManager?.ShowNotification("Clicky Claude", "Voice is ready: hold Ctrl+Alt and talk."));
        }
        catch (Exception ex)
        {
            DebugLog.Write("[VOICE] local speech model download failed", ex);
        }
    }

    private ISpeechSynthesizer BuildTtsClient()
    {
        var outputDeviceId = _settingsStore!.SpeakerDeviceId;
        switch (SpeechOutputEngine)
        {
            case SpeechServices.ElevenLabs:
                var key = _secretsStore!.Read(SecretsStore.ElevenLabsApiKey) ?? "";
                // A refused cloud voice (a library voice on a free plan, no credits) falls back to
                // a Windows voice instead of going silent, and the user is told why once per run.
                var cloud = new FallbackSpeechSynthesizer(
                    new ElevenLabsTtsClient(key, _settingsStore.ElevenLabsVoiceId, outputDeviceId),
                    () => BuildWindowsVoice(outputDeviceId));
                cloud.FellBack += OnCloudVoiceFailed;
                return cloud;
            case SpeechServices.WindowsVoice:
                return BuildWindowsVoice(outputDeviceId);
            default:
                return new NullSpeechSynthesizer();
        }
    }

    private static ISpeechSynthesizer BuildWindowsVoice(string outputDeviceId)
    {
        try
        {
            return new WindowsSpeechSynthesizer(outputDeviceId, Environment.GetEnvironmentVariable("CLICKY_WINDOWS_VOICE"));
        }
        catch (Exception ex)
        {
            DebugLog.Write("[VOICE] Windows speech synthesis unavailable", ex);
            return new NullSpeechSynthesizer();
        }
    }

    private bool _toldCloudVoiceFailed;

    private void OnCloudVoiceFailed(Exception error)
    {
        DebugLog.Write("[VOICE] ElevenLabs failed, using the Windows voice", error);
        SpeechServices.CloudVoiceProblem = SettingsViewModel.ElevenLabsProblem(error);
        if (_toldCloudVoiceFailed) return;
        _toldCloudVoiceFailed = true;
        var why = SettingsViewModel.ElevenLabsProblem(error);
        SpeechServices.CloudVoiceProblem = why;
        Dispatcher.InvokeAsync(() => _trayIconManager?.ShowNotification(
            "Speaking with the Windows voice", why + " Change it in Settings → Voice.", isError: true));
    }

    /// <summary>
    /// Builds the list of (provider, model) entries for the tray Model submenu.
    /// Items whose required API key is missing are disabled with a tooltip.
    /// </summary>
    internal List<ModelMenuEntry> BuildModelMenuEntries()
    {
        return LlmProviderCatalog.Models
            .Select(m => new ModelMenuEntry
            {
                Provider = m.Provider,
                Model = m.Model,
                DisplayName = m.DisplayName,
                IsEnabled = true,
            })
            .ToList();
    }

    /// <summary>
    /// Returns a user-friendly display name for the current (provider, model) pair.
    /// </summary>
    /// <summary>The companion cursor's look for each voice state.</summary>
    internal static CompanionCursorState ToCursorState(VoiceState state) => state switch
    {
        VoiceState.Listening => CompanionCursorState.Listening,
        VoiceState.Processing => CompanionCursorState.Thinking,
        VoiceState.Responding => CompanionCursorState.Speaking,
        _ => CompanionCursorState.Idle,
    };

    internal static string GetModelDisplayName(string provider, string model) =>
        LlmProviderCatalog.DisplayName(provider, model);

    private void RefreshModelMenu()
    {
        if (_trayIconManager is null || _settingsStore is null) return;
        var entries = BuildModelMenuEntries();
        _trayIconManager.UpdateModelMenu(entries, _settingsStore.LlmProvider, _settingsStore.LlmModel);
    }

    private async void OnModelSelected(object? sender, ModelSelectedEventArgs e)
    {
        if (_settingsStore is null || _secretsStore is null || _companionManager is null) return;

        var fromProvider = _settingsStore.LlmProvider;
        var fromModel = _settingsStore.LlmModel;

        // No-op if the user clicked the already-active model.
        if (fromProvider == e.Provider && fromModel == e.Model) return;

        // Update settings store.
        _settingsStore.LlmProvider = e.Provider;
        _settingsStore.LlmModel = e.Model;

        // Build new LLM client and swap it into the running CompanionManager.
        var newClient = BuildLlmClient();
        await _companionManager.SwapLlmClientAsync(newClient, e.Provider, e.Model);

        // Update the ViewModel display.
        if (_companionViewModel is not null)
            _companionViewModel.LlmModelDisplay = GetModelDisplayName(e.Provider, e.Model);

        // Refresh the tray menu to reflect the new active model.
        RefreshModelMenu();

        // Track analytics event.
        ClickyAnalytics.TrackModelSwitched(fromProvider, fromModel, e.Provider, e.Model);
    }

    /// <summary>
    /// Checks whether the currently-selected provider's LLM key and both audio
    /// keys are present in the SecretsStore.
    /// </summary>
    internal static bool HasRequiredKeys(SecretsStore secrets, SettingsStore settings)
    {
        // Both AI services sign in through their own local CLI, and the voice
        // keys are optional (typed prompts and text replies work without them).
        var provider = LlmProviderCatalog.NormalizeProvider(settings.LlmProvider);
        return provider is LlmProviderCatalog.ClaudeCode or LlmProviderCatalog.Codex;
    }

    /// <summary>Speech-to-text is set up, so push-to-talk can record.</summary>
    internal static bool HasVoiceInput(SecretsStore secrets) => secrets.Exists(SecretsStore.AssemblyAiApiKey);

    /// <summary>Text-to-speech is set up, so replies can be spoken.</summary>
    internal static bool HasSpeechOutput(SecretsStore secrets) => secrets.Exists(SecretsStore.ElevenLabsApiKey);

    private void NormalizeProviderSettings()
    {
        if (_settingsStore is null) return;

        var provider = LlmProviderCatalog.NormalizeProvider(_settingsStore.LlmProvider);
        if (_settingsStore.LlmProvider != provider)
            _settingsStore.LlmProvider = provider;

        var model = LlmProviderCatalog.NormalizeModel(provider, _settingsStore.LlmModel);
        if (_settingsStore.LlmModel != model)
            _settingsStore.LlmModel = model;
    }

    /// <summary>
    /// Called when CompanionManager detects a key-related pipeline error (e.g. 401).
    /// Surfaces the error to the user and opens the panel on Settings.
    /// </summary>
    private void OnPipelineKeyError(object? sender, System.EventArgs e)
    {
        Dispatcher.InvokeAsync(() => _promptBox?.OpenPanel(PanelPage.Settings));
    }

    private async Task ProbeMicrophonePermissionAsync()
    {
        var granted = await MicrophonePermissions.ProbeAsync().ConfigureAwait(false);
        await Dispatcher.InvokeAsync(() =>
        {
            if (_companionViewModel is not null)
            {
                _companionViewModel.HasMicrophonePermission = granted;
            }
        });
    }

    private async Task ProbeScreenCapturePermissionAsync()
    {
        var granted = await ScreenCapturePermissions.ProbeAsync().ConfigureAwait(false);
        await Dispatcher.InvokeAsync(() =>
        {
            if (_companionViewModel is not null)
            {
                _companionViewModel.HasScreenCapturePermission = granted;
            }
        });
    }

    private void OnTrayIconClicked(object? sender, System.EventArgs e)
    {
        _promptBox?.OpenPanel(PanelPage.Chat);
    }

    private void OnSettingsClicked(object? sender, System.EventArgs e)
    {
        ClickyAnalytics.TrackSettingsOpened();
        _promptBox?.OpenPanel(PanelPage.Settings);
    }

    private void OnOverlayTestRequested(object? sender, OverlayTestRequestedEventArgs e)
    {
        _overlayManager?.TestFlyToPreset(e.PresetId);
    }

    private void OnDesktopSmokeTestRequested(object? sender, System.EventArgs e)
    {
        if (_companionManager is null)
            return;

        if (_pointingSmokeWindow is null)
        {
            _pointingSmokeWindow = new PointingSmokeWindow(_companionManager);
            _pointingSmokeWindow.Closed += (_, _) => _pointingSmokeWindow = null;
        }

        _pointingSmokeWindow.Show();
        _pointingSmokeWindow.Activate();
    }

    private void OnProviderTimingDiagnosticsRequested(object? sender, System.EventArgs e)
    {
        if (_companionManager is null)
            return;

        _ = Task.Run(() => _companionManager.RunProviderTimingDiagnosticsAsync());
    }

    private void OnSettingsWindowSaved(object? sender, System.EventArgs e)
    {
        SyncSharedKnowledge();
        // Settings were saved — rebuild all clients with the new keys/config.
        _companionViewModel?.ClearError();
        if (_companionViewModel is not null && _settingsStore is not null)
            _companionViewModel.GamerModeEnabled = _settingsStore.GamerModeEnabled;
        if (_overlayManager is not null && _settingsStore is not null)
            _overlayManager.GamerModeEnabled = _settingsStore.GamerModeEnabled;
        if (_pushToTalkHook is not null && _settingsStore is not null)
        {
            _pushToTalkHook.RightWinOpensPrompt = _settingsStore.RightWinOpensPrompt;
            _pushToTalkHook.Chord = _settingsStore.PushToTalkChord;
        }
        if (_companionViewModel is not null && _settingsStore is not null)
            _companionViewModel.PushToTalkShortcut = _settingsStore.PushToTalkChord;
        if (_settingsStore is not null)
            _trayIconManager?.SetTalkChord(_settingsStore.PushToTalkChord.DisplayName());
        BuildAndStartCompanionManager();

        // Update model display and refresh menu (keys may have changed).
        if (_companionViewModel is not null && _settingsStore is not null)
            _companionViewModel.LlmModelDisplay = GetModelDisplayName(
                _settingsStore.LlmProvider, _settingsStore.LlmModel);
        RefreshModelMenu();
    }

    /// <summary>
    /// Polls permissions every 1.5 s so the onboarding panel reflects real-time
    /// state as the user grants access in Windows Settings.
    /// </summary>
    private void OnPermissionPollTick(object? sender, System.EventArgs e)
    {
        _ = RefreshPermissionsAsync();
    }

    private async Task RefreshPermissionsAsync()
    {
        var micTask = MicrophonePermissions.ProbeAsync();
        var captureTask = ScreenCapturePermissions.ProbeAsync();

        var micGranted = await micTask.ConfigureAwait(false);
        var captureGranted = await captureTask.ConfigureAwait(false);

        await Dispatcher.InvokeAsync(() =>
        {
            if (_companionViewModel is null) return;

            _companionViewModel.HasMicrophonePermission = micGranted;
            _companionViewModel.HasScreenCapturePermission = captureGranted;

            if (_companionViewModel.AllPermissionsGranted &&
                !_companionViewModel.HasCompletedOnboarding)
            {
                if (_settingsStore is not null)
                    _settingsStore.OnboardingComplete = true;
                _companionViewModel.HasCompletedOnboarding = true;
            }
        });
    }

    /// <summary>
    /// Seeds API keys from a <c>.env</c> file in the exe's directory (or repo root)
    /// and/or system environment variables. The .env file is gitignored so keys
    /// never leak into source control or AI context. Keys already in secrets.bin
    /// are not overwritten.
    /// </summary>
    private static void SeedSecretsFromEnvironment(SecretsStore secrets)
    {
        // Load .env file next to the exe (repo root for published builds).
        var envFile = Path.Combine(AppContext.BaseDirectory, ".env");
        var envVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(envFile))
        {
            foreach (var line in File.ReadAllLines(envFile))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                var eqIdx = trimmed.IndexOf('=');
                if (eqIdx <= 0) continue;
                var key = trimmed[..eqIdx].Trim();
                var val = trimmed[(eqIdx + 1)..].Trim();
                envVars[key] = val;
            }
        }

        static void Seed(SecretsStore s, string envVar, string secretKey,
            Dictionary<string, string> fileVars)
        {
            if (s.Exists(secretKey)) return;
            // .env file takes precedence, fall back to system env var.
            if (!fileVars.TryGetValue(envVar, out var value) || string.IsNullOrWhiteSpace(value))
                value = Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrWhiteSpace(value))
                s.Write(secretKey, value);
        }

        Seed(secrets, "CLICKY_ANTHROPIC_KEY", SecretsStore.AnthropicApiKey, envVars);
        Seed(secrets, "CLICKY_OPENAI_KEY", SecretsStore.OpenAiApiKey, envVars);
        Seed(secrets, "CLICKY_ZAI_KEY", SecretsStore.ZaiApiKey, envVars);
        Seed(secrets, "CLICKY_ASSEMBLYAI_KEY", SecretsStore.AssemblyAiApiKey, envVars);
        Seed(secrets, "CLICKY_ELEVENLABS_KEY", SecretsStore.ElevenLabsApiKey, envVars);
    }

    /// <summary>
    /// Migrates onboarded and analyticsOptOut values from HKCU\Software\Clicky
    /// registry keys (US-014/US-016) to SettingsStore on first run of US-019 code.
    /// </summary>
    private static void MigrateRegistrySettings(SettingsStore settings)
    {
        try
        {
            if (!settings.OnboardingComplete && OnboardingService.HasCompletedOnboarding())
            {
                settings.OnboardingComplete = true;
            }

            if (!settings.AnalyticsOptOut && ClickyAnalytics.IsOptedOut())
            {
                settings.AnalyticsOptOut = true;
            }
        }
        catch
        {
            // Migration is best-effort — don't block startup.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _commandChannel?.Dispose();
        _guide?.Dispose();
        _markup?.Clear();
        _agentTasks?.Dispose();
        // Hard deadline: force-kill the process after 3s no matter what.
        // This runs on a thread-pool thread so a blocked UI thread can't prevent it.
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000);
            Environment.Exit(0);
        });

        // 1. Stop timers and analytics first (no async work).
        _permissionPollTimer?.Stop();
        _permissionPollTimer = null;

        _autoUpdateService?.Dispose();
        _autoUpdateService = null;
        _devUpdates?.Dispose();
        _devUpdates = null;

        ClickyAnalytics.Shutdown();

        // 2. Async-dispose CompanionManager with 2s timeout for background tasks.
        if (_companionManager is not null)
        {
            _companionManager.OpenSettingsRequested -= OnPipelineKeyError;
            try { _companionManager.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
            _companionManager = null;
        }

        // 3. Dispose overlay manager.
        _overlayManager?.Dispose();
        _overlayManager = null;

        // 4. Dispose push-to-talk hook.
        _pushToTalkHook?.Dispose();
        _pushToTalkHook = null;

        // 5. Dispose tray icon (must happen on UI thread to avoid ghost icons).
        if (_trayIconManager is not null)
        {
            _trayIconManager.TrayIconClicked -= OnTrayIconClicked;
            _trayIconManager.SettingsClicked -= OnSettingsClicked;
            _trayIconManager.ModelSelected -= OnModelSelected;
            _trayIconManager.OverlayTestRequested -= OnOverlayTestRequested;
            _trayIconManager.DesktopSmokeTestRequested -= OnDesktopSmokeTestRequested;
            _trayIconManager.ProviderTimingDiagnosticsRequested -= OnProviderTimingDiagnosticsRequested;
            _trayIconManager.Dispose();
            _trayIconManager = null;
        }
        _pointingSmokeWindow?.Close();
        _pointingSmokeWindow = null;
        _companionPanel?.Close();
        _sessionRecorder?.Dispose();
        _promptBox?.Close();

        // Dispose the mutex (releases ownership automatically).
        // Do NOT call ReleaseMutex() — OnExit may run on a different thread
        // than OnStartup, causing an ApplicationException.
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        base.OnExit(e);

        // Explicit exit — don't rely on WPF's natural shutdown which can stall
        // if any foreground thread is still alive.
        Environment.Exit(0);
    }
}
