using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>
/// Settings, shown inside the island's panel (top-right "Settings"). Was the
/// separate SettingsWindow. Bind a fresh <see cref="SettingsViewModel"/> with
/// <see cref="Load"/> each time the page opens, so it shows what is saved now.
/// </summary>
public partial class SettingsView : UserControl
{
    private SettingsViewModel? _viewModel;
    private bool _firstRun;

    /// <summary>Raised after a successful save.</summary>
    public event EventHandler? SettingsSaved;

    public SettingsView()
    {
        InitializeComponent();
        // Don't inherit the island's view model: these bindings are for SettingsViewModel only.
        DataContext = null;
        VersionText.Text = $"Clicky Claude {VersionInfo.Current}";
        BasePromptBox.Text = CompanionManager.StructuredPointingSystemPrompt;
        ShowCategory(SettingsCategory.Model);
    }

    /// <summary>The settings categories, in the order of the bar.</summary>
    public enum SettingsCategory { Model, Voice, Shortcuts, Skills, Sharing, Prompt, General }

    private bool _syncingCategory;

    /// <summary>Shows one category (the bar's selection follows).</summary>
    public void ShowCategory(SettingsCategory category)
    {
        _syncingCategory = true;
        foreach (var (tab, page, which) in Categories())
        {
            tab.IsChecked = which == category;
            page.Visibility = which == category ? Visibility.Visible : Visibility.Collapsed;
        }
        _syncingCategory = false;
        Scroller.ScrollToTop();
        if (category == SettingsCategory.Skills) _viewModel?.RefreshSkills();
    }

    public SettingsCategory CurrentCategory =>
        Categories().FirstOrDefault(c => c.Page.Visibility == Visibility.Visible).Which;

    private IEnumerable<(System.Windows.Controls.Primitives.ToggleButton Tab, FrameworkElement Page, SettingsCategory Which)> Categories()
    {
        yield return (ModelTab, ModelCategory, SettingsCategory.Model);
        yield return (VoiceTab, VoiceCategory, SettingsCategory.Voice);
        yield return (ShortcutsTab, ShortcutsCategory, SettingsCategory.Shortcuts);
        yield return (SkillsTab, SkillsCategory, SettingsCategory.Skills);
        yield return (KnowledgeTab, KnowledgeCategory, SettingsCategory.Sharing);
        yield return (PromptTab, PromptCategory, SettingsCategory.Prompt);
        yield return (GeneralTab, GeneralCategory, SettingsCategory.General);
    }

    private void Category_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingCategory) return;
        var picked = Categories().FirstOrDefault(c => ReferenceEquals(c.Tab, sender));
        if (picked.Tab is not null) ShowCategory(picked.Which);
    }

    private async void ChooseVoice_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null) return;
        VoicesPanel.Visibility = Visibility.Visible;
        await _viewModel.LoadElevenLabsVoicesAsync();
    }

    private void VoicesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is null || VoicesList.SelectedItem is not SettingsViewModel.VoiceChoice voice) return;
        if (!voice.Usable)
        {
            VoicesList.SelectedItem = null; // the plan can't use it through the API: picking it would fail again
            return;
        }
        _viewModel.ElevenLabsVoiceId = voice.Id;
        VoicesPanel.Visibility = Visibility.Collapsed;
        VoiceIdBox.Focus();
    }

    private void OpenSkillsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(ClaudeSkills.DefaultRoot);
            Process.Start(new ProcessStartInfo("explorer.exe", ClaudeSkills.DefaultRoot) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            DebugLog.Write("[SETTINGS] could not open the skills folder", ex);
        }
    }

    /// <summary>Shows <paramref name="viewModel"/>; <paramref name="access"/> feeds the read-only Access rows.</summary>
    public void Load(SettingsViewModel viewModel, CompanionViewModel? access, bool firstRun = false)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.SettingsSaved -= OnViewModelSettingsSaved;
        }

        _viewModel = viewModel;
        _firstRun = firstRun;
        DataContext = viewModel;
        AccessRows.DataContext = access;
        AccessRows.Visibility = access is null ? Visibility.Collapsed : Visibility.Visible;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.SettingsSaved += OnViewModelSettingsSaved;

        AssemblyAiKeyBox.Clear();
        ElevenLabsKeyBox.Clear();
        SavedText.BeginAnimation(OpacityProperty, null);
        SavedText.Opacity = 0;
        Scroller.ScrollToTop();
        if (firstRun) ShowCategory(SettingsCategory.Model);
        UpdateSavedKeyVisibility();
        UpdateTestButtonStates();
        if (firstRun) _viewModel.ValidateRequiredFields();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.AssemblyAiKeyIsSaved) or nameof(SettingsViewModel.ElevenLabsKeyIsSaved))
            Dispatcher.Invoke(UpdateSavedKeyVisibility);

        if (e.PropertyName is nameof(SettingsViewModel.AssemblyAiTestState) or nameof(SettingsViewModel.ElevenLabsTestState))
            Dispatcher.Invoke(UpdateTestButtonStates);
    }

    private void OnViewModelSettingsSaved(object? sender, EventArgs e) => Dispatcher.Invoke(() =>
    {
        // Confirm in place: the page stays open, so say it worked.
        var show = new DoubleAnimationUsingKeyFrames();
        show.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.15))));
        show.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.8))));
        show.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.3))));
        SavedText.BeginAnimation(OpacityProperty, SystemParameters.ClientAreaAnimation ? show : null);
        if (!SystemParameters.ClientAreaAnimation) SavedText.Opacity = 1;
        SettingsSaved?.Invoke(this, EventArgs.Empty);
    });

    public bool IsFirstRun => _firstRun;

    // ===== Claude accounts =====

    private ClaudeAccountStore? _accounts;
    private ClaudeAccountSignIn? _signIn;
    private bool _signingIn;

    /// <summary>Shows the Claude accounts (only while the Claude service is picked) and refreshes who each one is.</summary>
    public void ShowAccounts(ClaudeAccountStore? accounts, ClaudeAccountSignIn? signIn)
    {
        if (_accounts is not null) _accounts.Changed -= OnAccountsChanged;
        _accounts = accounts;
        _signIn = signIn;
        if (_accounts is not null) _accounts.Changed += OnAccountsChanged;
        ProviderCombo.SelectionChanged -= OnProviderChanged;
        ProviderCombo.SelectionChanged += OnProviderChanged;
        RefreshAccounts();
        if (_signIn is not null && !_signingIn) _ = _signIn.RefreshAsync();
    }

    private void OnProviderChanged(object sender, SelectionChangedEventArgs e) => RefreshAccounts();

    private void OnAccountsChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(RefreshAccounts);

    private void RefreshAccounts()
    {
        var claude = ProviderCombo.SelectedValue as string is null or LlmProviderCatalog.ClaudeCode;
        AccountsSection.Visibility = _accounts is not null && claude ? Visibility.Visible : Visibility.Collapsed;
        if (_accounts is null) return;

        var list = _accounts.Accounts;
        var current = _accounts.Current;
        AccountsList.ItemsSource = list.Select((a, i) => new AccountItem(a, i, a.Id == current.Id, _accounts.RestingUntil(a))).ToList();
        AddAccountButton.IsEnabled = !_signingIn;
    }

    private async void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        if (_signIn is null || _signingIn) return;
        _signingIn = true;
        AddAccountButton.IsEnabled = false;
        // The browser may still be signed in as the first account: say which one to use.
        AccountMessage.Text = "Sign in with the other account in the browser that opens, then come back.";
        try
        {
            var result = await _signIn.AddAsync();
            AccountMessage.Text = result.Message;
        }
        finally
        {
            _signingIn = false;
            RefreshAccounts();
        }
    }

    private void AccountUseFirst_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AccountItem item }) _accounts?.MoveToFront(item.Id);
    }

    private void AccountRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AccountItem item } || _accounts is null) return;
        _accounts.Remove(item.Id);
        AccountMessage.Text = $"Removed {item.Name}.";
    }

    /// <summary>One account row: who it is, whether it is in use or resting, and what can be done with it.</summary>
    public sealed class AccountItem(ClaudeAccount account, int index, bool inUse, DateTimeOffset? restingUntil)
    {
        public string Id { get; } = account.Id;
        public string Name { get; } = account.Email ?? (account.IsDefault ? "Your Claude Code sign-in" : "Claude account");
        public bool InUse { get; } = inUse;

        public string State { get; } = restingUntil is { } until
            ? $"Usage limit reached · back {When(until)}"
            : string.Join(" · ", new[]
            {
                inUse ? "In use" : null,
                account.Plan is { Length: > 0 } plan ? char.ToUpperInvariant(plan[0]) + plan[1..] : null,
                account.IsDefault && account.Email is not null ? "Claude Code's own sign-in" : null,
            }.Where(s => s is not null));

        public bool HasState => State.Length > 0;
        public bool CanMoveUp { get; } = index > 0;
        public bool CanRemove { get; } = !account.IsDefault;

        private static string When(DateTimeOffset at) =>
            at.Date == DateTimeOffset.Now.Date
                ? "at " + at.ToLocalTime().ToString("t", System.Globalization.CultureInfo.CurrentCulture)
                : at.ToLocalTime().ToString("ddd, t", System.Globalization.CultureInfo.CurrentCulture);
    }

    // -- Saved key placeholder toggle --

    private void UpdateSavedKeyVisibility()
    {
        if (_viewModel is null) return;
        SetSavedKeyState(AssemblyAiKeyBox, AssemblyAiSavedPlaceholder, AssemblyAiChangeBtn, _viewModel.AssemblyAiKeyIsSaved);
        SetSavedKeyState(ElevenLabsKeyBox, ElevenLabsSavedPlaceholder, ElevenLabsChangeBtn, _viewModel.ElevenLabsKeyIsSaved);
    }

    private static void SetSavedKeyState(PasswordBox box, TextBox placeholder, Button change, bool isSaved)
    {
        box.Visibility = isSaved ? Visibility.Collapsed : Visibility.Visible;
        placeholder.Visibility = isSaved ? Visibility.Visible : Visibility.Collapsed;
        change.Visibility = isSaved ? Visibility.Visible : Visibility.Collapsed;
    }

    // -- Test button state --

    private void UpdateTestButtonStates()
    {
        if (_viewModel is null) return;
        ApplyTestState(AssemblyAiTestBtn, _viewModel.AssemblyAiTestState, _viewModel.AssemblyAiTestError);
        ApplyTestState(ElevenLabsTestBtn, _viewModel.ElevenLabsTestState, _viewModel.ElevenLabsTestError);
        // A failed test says why under the key, not only in the button's tooltip.
        ShowTestError(AssemblyAiTestError, _viewModel.AssemblyAiTestState, _viewModel.AssemblyAiTestError);
        ShowTestError(ElevenLabsTestError, _viewModel.ElevenLabsTestState, _viewModel.ElevenLabsTestError);
    }

    private static void ShowTestError(TextBlock line, TestState state, string? error)
    {
        var show = state == TestState.Failure && !string.IsNullOrWhiteSpace(error);
        line.Text = show ? error : "";
        line.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyTestState(Button btn, TestState state, string? errorMessage)
    {
        btn.ClearValue(ForegroundProperty);
        switch (state)
        {
            case TestState.None:
                btn.Content = "Test";
                btn.ToolTip = null;
                btn.IsEnabled = true;
                break;
            case TestState.Testing:
                btn.Content = "Testing";
                btn.IsEnabled = false;
                break;
            case TestState.Success:
                btn.Content = "Works";
                btn.Foreground = (Brush)FindResource("Success");
                btn.ToolTip = "Key is valid";
                btn.IsEnabled = true;
                break;
            case TestState.Failure:
                btn.Content = "Failed";
                btn.Foreground = (Brush)FindResource("Error");
                btn.ToolTip = errorMessage ?? "Check your key";
                btn.IsEnabled = true;
                break;
        }
    }

    // -- Keys (PasswordBox doesn't support binding) --

    private void AssemblyAiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.AssemblyAiApiKey = AssemblyAiKeyBox.Password;
    }

    private void ElevenLabsKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.ElevenLabsApiKey = ElevenLabsKeyBox.Password;
    }

    private void AssemblyAiChange_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.ClearAssemblyAiKey();
        AssemblyAiKeyBox.Focus();
    }

    private void ElevenLabsChange_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.ClearElevenLabsKey();
        ElevenLabsKeyBox.Focus();
    }

    private async void AssemblyAiTest_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) await _viewModel.TestAssemblyAiAsync();
    }

    private async void ElevenLabsTest_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) await _viewModel.TestElevenLabsAsync();
    }

    private void AssemblyAiLink_Click(object sender, RoutedEventArgs e) => OpenUrl("https://www.assemblyai.com/app/account");

    private void ElevenLabsLink_Click(object sender, RoutedEventArgs e) => OpenUrl("https://elevenlabs.io/app/settings/api-keys");

    private void Save_Click(object sender, RoutedEventArgs e) => _viewModel?.Save();

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* best effort */ }
    }
}
