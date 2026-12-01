using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>
/// Right-click on any Clicky window → "Report a problem here…" / "Request a
/// change here…". The report (<see cref="IssueReport"/>) is saved under
/// <c>%APPDATA%\Clicky\reports</c> with a screenshot and copied to the clipboard,
/// ready to hand to an AI coding tool. Text fields keep Cut/Copy/Paste in the
/// same menu, so nothing is lost by replacing their default one.
/// </summary>
internal sealed class ReportService
{
    private const int LogLines = 60;

    private readonly IssueReportStore _store;
    private readonly Func<IEnumerable<KeyValuePair<string, string>>> _appState;
    private readonly Func<IReadOnlyList<SessionTurn>> _recentTurns;
    private readonly Action<string, string> _saved;

    /// <param name="appState">Clicky's state that isn't in any one window (voice state, prompt, reply, model…).</param>
    /// <param name="recentTurns">The last turns of the current session.</param>
    /// <param name="saved">Called with the report's title and path once it is written.</param>
    public ReportService(IssueReportStore store, Func<IEnumerable<KeyValuePair<string, string>>> appState,
        Func<IReadOnlyList<SessionTurn>> recentTurns, Action<string, string> saved)
    {
        _store = store;
        _appState = appState;
        _recentTurns = recentTurns;
        _saved = saved;
    }

    /// <summary>Adds the report menu to every window this app opens, now and later.</summary>
    public void Install()
    {
        EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewMouseRightButtonUpEvent,
            new MouseButtonEventHandler(OnRightClick));
    }

    /// <summary>The menu currently open, if any.</summary>
    internal ContextMenu? OpenMenu { get; private set; }

    private void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        // The report card itself, and anything not inside a window, keep their normal menus.
        if (e.Handled || sender is not Window window || window is ReportWindow) return;
        if (e.OriginalSource is not DependencyObject source) return;

        var menu = OpenMenu = BuildMenu(window, source);
        menu.Closed += (_, _) => { if (OpenMenu == menu) OpenMenu = null; };
        menu.PlacementTarget = source as UIElement ?? window;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
        e.Handled = true;
    }

    /// <summary>The menu for a right-click on <paramref name="source"/>; public for the design preview.</summary>
    public ContextMenu BuildMenu(Window window, DependencyObject source)
    {
        var menu = new ContextMenu { Style = window.TryFindResource("ClickyMenu") as Style };

        // Editing commands for the field under the cursor: this menu replaces the field's own.
        if (FindAncestor<TextBox>(source) is { } box)
        {
            if (!box.IsReadOnly) menu.Items.Add(Command("Cut", ApplicationCommands.Cut, box));
            menu.Items.Add(Command("Copy", ApplicationCommands.Copy, box));
            if (!box.IsReadOnly) menu.Items.Add(Command("Paste", ApplicationCommands.Paste, box));
            menu.Items.Add(Command("Select all", ApplicationCommands.SelectAll, box));
            menu.Items.Add(new Separator());
        }
        else if (FindAncestor<PasswordBox>(source) is { } secret)
        {
            menu.Items.Add(Command("Paste", ApplicationCommands.Paste, secret));
            menu.Items.Add(new Separator());
        }

        // Whole texts under the cursor (a turn's question and reply), no selecting needed.
        var copies = CopyItemsAt(window, source).Where(c => !string.IsNullOrWhiteSpace(c.Value)).ToList();
        foreach (var (header, text) in copies)
            menu.Items.Add(Item(header, () => CopyText(text)));
        if (copies.Count > 0) menu.Items.Add(new Separator());

        menu.Items.Add(Item("Report a problem here…", () => StartReport(window, source, IssueReportKind.Problem)));
        menu.Items.Add(Item("Request a change here…", () => StartReport(window, source, IssueReportKind.Change)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Open reports folder", OpenFolder));
        return menu;
    }

    /// <summary>
    /// Captures the context at once (the panel can change while the user writes),
    /// then asks for their words.
    /// </summary>
    private void StartReport(Window window, DependencyObject source, IssueReportKind kind)
    {
        var chain = ReportCollector.Chain(source);
        var screenshot = ReportCollector.Screenshot(window, ReportCollector.Target(source));
        var state = new List<KeyValuePair<string, string>>();
        if (window is IReportState own) state.AddRange(own.ReportState());
        if (ReportCollector.DataOf(source, window) is { } data) state.Add(new("Right-clicked item", data));
        try { state.AddRange(_appState()); } catch (Exception ex) { DebugLog.Write("[REPORT] app state failed", ex); }
        IReadOnlyList<SessionTurn> turns;
        try { turns = _recentTurns(); } catch { turns = Array.Empty<SessionTurn>(); }
        var log = IssueReportStore.Tail(DebugLog.LogFilePath, LogLines);
        var windowName = chain.LastOrDefault(e => e.SourceFile is not null && e.Type == window.GetType().Name)?.ToString()
            ?? window.GetType().Name;

        var about = chain.Count == 0 ? window.GetType().Name
            : chain.Count == 1 ? chain[0].ToString()
            : $"{Short(chain[0])} in {window.GetType().Name}";
        var dialog = new ReportWindow(kind, about);
        dialog.Saved += (finalKind, note) =>
        {
            var report = new IssueReport(finalKind, note, DateTimeOffset.Now, windowName, chain, state, turns, log,
                ReportCollector.EnvironmentInfo());
            try
            {
                var path = _store.Save(report, screenshot);
                var markdown = System.IO.File.ReadAllText(path);
                try { Clipboard.SetText(markdown); }
                catch (System.Runtime.InteropServices.COMException) { /* clipboard busy: the file is still there */ }
                DebugLog.Write($"[REPORT] saved kind={finalKind} path={path} chars={note.Length}");
                _saved(report.Title, path);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                DebugLog.Write("[REPORT] could not save", ex);
                MessageBox.Show("Clicky couldn't save the report: " + ex.Message, "Clicky Claude");
            }
        };
        dialog.PlaceAtCursor();
        dialog.Show();
        dialog.Activate();
    }

    /// <summary>The nearest data item that offers copies, else what the window offers for that spot.</summary>
    private static IEnumerable<KeyValuePair<string, string>> CopyItemsAt(Window window, DependencyObject source)
    {
        for (var node = source; node is not null and not Window; node = Parent(node))
        {
            if (node is FrameworkElement { DataContext: ICopyItems item }) return item.CopyItems();
        }
        return window is ICopySource own ? own.CopyItems(source) : Array.Empty<KeyValuePair<string, string>>();
    }

    private static DependencyObject? Parent(DependencyObject node) => node is System.Windows.Media.Visual
        ? System.Windows.Media.VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node)
        : LogicalTreeHelper.GetParent(node);

    private static void CopyText(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException ex) { DebugLog.Write("[COPY] clipboard busy", ex); }
    }

    private void OpenFolder()
    {
        System.IO.Directory.CreateDirectory(_store.Root);
        Process.Start(new ProcessStartInfo(_store.Root) { UseShellExecute = true });
    }

    /// <summary>Button “Send” (without ids or file): enough to recognise the spot.</summary>
    private static string Short(ReportElement element) =>
        element.Text is { Length: > 0 } text ? $"{element.Type} “{text}”" : element.Name ?? element.AutomationId ?? element.Type;

    private static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private static MenuItem Command(string header, RoutedUICommand command, IInputElement target) =>
        new() { Header = header, Command = command, CommandTarget = target };

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        for (; node is not null; node = node is System.Windows.Media.Visual
                 ? System.Windows.Media.VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node)
                 : LogicalTreeHelper.GetParent(node))
        {
            if (node is T found) return found;
            if (node is Window) return null;
        }
        return null;
    }
}
