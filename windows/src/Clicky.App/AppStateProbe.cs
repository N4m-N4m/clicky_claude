using System.Text;
using System.Windows.Automation;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>
/// Reads the app the user works in through UI Automation, so a guide sees the app's
/// own state and not only pixels: what a click landed on, the window title, the
/// focused control, and the dialogs and menus that are open. Every read runs off the
/// UI thread with a short timeout: a busy or unresponsive app must never hold up a guide.
/// </summary>
internal static class AppStateProbe
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(600);

    /// <summary>"'Clipping Path' (menu item) in 'Object'", or null when the app doesn't say.</summary>
    public static Task<string?> DescribeAtAsync(System.Drawing.Point screenPoint) => Run(() =>
    {
        var element = AutomationElement.FromPoint(new System.Windows.Point(screenPoint.X, screenPoint.Y));
        if (element is null || element.Current.ProcessId == Environment.ProcessId) return null;

        // Unnamed parts (a glyph inside a button) take the name of the nearest named parent.
        var named = element;
        var walker = TreeWalker.ControlViewWalker;
        for (var i = 0; i < 3 && named is not null && string.IsNullOrWhiteSpace(named.Current.Name); i++)
            named = walker.GetParent(named);
        if (named is null || string.IsNullOrWhiteSpace(named.Current.Name)) return null;

        var text = $"{Quote(named.Current.Name)} ({TypeName(named)})";
        if (ContainerOf(named, walker) is { } container) text += " in " + Quote(container);
        return text;
    });

    /// <summary>A few lines on the app window: title, focused control, open dialogs and menus.</summary>
    public static Task<string?> SnapshotAsync(AppWindow? window) => window is null ? Task.FromResult<string?>(null) : Run(() =>
    {
        var sb = new StringBuilder();
        sb.Append("window: ").Append(Quote(window.Title)).Append(" (").Append(window.Process).AppendLine(")");

        var focused = AutomationElement.FocusedElement;
        if (focused is not null && focused.Current.ProcessId == window.ProcessId && !string.IsNullOrWhiteSpace(focused.Current.Name))
            sb.Append("focused: ").Append(Quote(focused.Current.Name)).Append(" (").Append(TypeName(focused)).AppendLine(")");

        // Other top-level windows of the same app: dialogs, open menus, floating panels.
        var open = AutomationElement.RootElement.FindAll(TreeScope.Children,
                new PropertyCondition(AutomationElement.ProcessIdProperty, window.ProcessId))
            .Cast<AutomationElement>()
            .Where(e => e.Current.NativeWindowHandle != window.Handle.ToInt32())
            .Select(e => (Name: e.Current.Name, Type: TypeName(e)))
            .Where(e => !string.IsNullOrWhiteSpace(e.Name) || e.Type == "menu")
            .Take(6)
            .Select(e => string.IsNullOrWhiteSpace(e.Name) ? e.Type : $"{Quote(e.Name)} ({e.Type})")
            .ToList();
        if (open.Count > 0) sb.Append("also open: ").AppendLine(string.Join("; ", open));
        return sb.ToString().TrimEnd();
    });

    private static async Task<string?> Run(Func<string?> read)
    {
        var work = Task.Run(() =>
        {
            try { return read(); }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException
                                           or System.Runtime.InteropServices.COMException or TimeoutException)
            {
                return null;
            }
        });
        try
        {
            return await work.WaitAsync(Timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            DebugLog.Write("[GUIDE] ui automation read timed out");
            return null; // the read finishes on its own; its answer is simply too late
        }
    }

    /// <summary>The nearest named window, menu or pane around an element, if it isn't the element itself.</summary>
    private static string? ContainerOf(AutomationElement element, TreeWalker walker)
    {
        var node = walker.GetParent(element);
        for (var i = 0; i < 8 && node is not null && node != AutomationElement.RootElement; i++, node = walker.GetParent(node))
        {
            var type = node.Current.ControlType;
            if ((type == ControlType.Window || type == ControlType.Menu || type == ControlType.MenuItem || type == ControlType.Group ||
                 type == ControlType.Tab || type == ControlType.TabItem) && !string.IsNullOrWhiteSpace(node.Current.Name))
                return node.Current.Name;
        }
        return null;
    }

    /// <summary>"ControlType.MenuItem" → "menu item".</summary>
    private static string TypeName(AutomationElement e)
    {
        var name = e.Current.ControlType.ProgrammaticName.Replace("ControlType.", "");
        var sb = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsUpper(c) && sb.Length > 0) sb.Append(' ');
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static string Quote(string text)
    {
        var line = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return "'" + (line.Length > 80 ? line[..79] + "…" : line) + "'";
    }
}
