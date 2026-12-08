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
        // WpfSnapshot --datacontext DesignData::PlanApproval renders the plan form.
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue as string is not ("plan" or "plan-skills")) return;
            if (e.NewValue as string == "plan-skills")
                ShowSkills(new[]
                {
                    new Clicky.Companion.SkillChoice("blender-addon-dev", "Build, extend, test and review Blender add-ons so their UI feels native."),
                    new Clicky.Companion.SkillChoice("image-gen", "Generate and edit images with GPT Image or FLUX."),
                });
            ActionText.Text = "Turn the MOME logo on Poster1.indd into a vector shape filled with the last swatch";
            DetailText.Visibility = Visibility.Collapsed;
            ShowPlan("1. Read the logo's frame and the Swatches list in InDesign\n2. Send the logo to Illustrator and image-trace it\n" +
                     "3. Place the traced shape back in the same position and size\n4. Fill it with the last swatch\n" +
                     "5. Hide the original PNG layer (kept as a backup)\n\nSize: medium, about 10 actions in InDesign and Illustrator");
        };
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

    /// <summary>
    /// The same window asking to start an agent's plan: the task as the headline, its numbered
    /// steps (and size) as the body, Start task / Not now. Not now has the focus, Esc declines.
    /// </summary>
    public static ConfirmActionWindow ForPlan(string summary, string steps, TimeSpan timeout,
        IReadOnlyList<Clicky.Companion.SkillChoice>? skills = null)
    {
        var window = new ConfirmActionWindow(summary, null, timeout);
        window.ShowPlan(steps);
        window.ShowSkills(skills);
        return window;
    }

    private List<SkillRow> _skills = new();

    private void ShowSkills(IReadOnlyList<Clicky.Companion.SkillChoice>? skills)
    {
        _skills = (skills ?? Array.Empty<Clicky.Companion.SkillChoice>()).Select(s => new SkillRow(s.Name, s.Description)).ToList();
        SkillsList.ItemsSource = _skills;
        SkillsArea.Visibility = _skills.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Whether the plan was started, and the skills left ticked.</summary>
    public Task<(bool Started, IReadOnlyList<string> Skills)> PlanDecision =>
        Decision.ContinueWith(t => (t.Result, (IReadOnlyList<string>)_skills.Where(s => s.Use).Select(s => s.Name).ToList()),
            TaskScheduler.Default);

    /// <summary>One skill row in the plan window.</summary>
    public sealed class SkillRow(string name, string? description)
    {
        public string Name { get; } = name;
        public string Description { get; } = description ?? "";
        public bool HasDescription => Description.Length > 0;
        public bool Use { get; set; } = true;
    }

    private void ShowPlan(string steps)
    {
        Title = "Start this task?";
        HeadingText.Text = "Start this task?";
        PlanText.Text = steps.Trim();
        PlanScroll.Visibility = Visibility.Visible;
        DenyButton.Content = "Not now";
        AllowButton.Content = "Start task";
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
