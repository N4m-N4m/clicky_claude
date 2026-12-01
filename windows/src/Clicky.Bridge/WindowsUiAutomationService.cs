using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;

namespace Clicky.Bridge;

/// <summary>
/// Inspects and drives open apps through Windows UI Automation, in the
/// background: controls are pressed, filled and toggled through their UIA
/// patterns, so the mouse and keyboard are never moved and the window does
/// not need to be in front.
///
/// The bridge is one process per call, so an element is addressed by its
/// window handle plus its child-index path in the UIA control view
/// ("0x1A2B:0.3.1"). Callers pass the name and control type they saw when
/// inspecting; when the element at that path no longer matches, the call
/// fails as stale instead of acting on a different control.
/// </summary>
public sealed class WindowsUiAutomationService
{
    private const int DefaultMaxDepth = 12;
    private const int DefaultMaxElements = 400;
    private const int MaxValueLength = 200;
    private const int MaxReadLength = 8000;

    public object ListWindows()
    {
        var self = Environment.ProcessId;
        var windows = new List<object>();
        foreach (var window in TopLevelWindows())
        {
            if (window.ProcessId == self) continue;
            windows.Add(new
            {
                handle = FormatHandle(window.Handle),
                title = window.Title,
                process = window.ProcessName,
                processId = window.ProcessId,
                minimized = window.Minimized,
                foreground = window.Handle == GetForegroundWindow(),
            });
        }
        return new { protocolVersion = "clicky.hermes.v1", ok = true, status = "ok", windows };
    }

    public object Inspect(JsonElement? parameters)
    {
        var window = ResolveWindow(ReadString(parameters, "window"));
        var query = ReadString(parameters, "query")?.Trim();
        var maxDepth = Math.Clamp(ReadInt(parameters, "maxDepth") ?? DefaultMaxDepth, 1, 40);
        var maxElements = Math.Clamp(ReadInt(parameters, "maxElements") ?? DefaultMaxElements, 1, 2000);

        var root = AutomationElement.FromHandle(window.Handle);
        var walker = TreeWalker.ControlViewWalker;
        var elements = new List<object>();
        var visited = 0;
        var truncated = false;

        void Walk(AutomationElement element, string path, int depth)
        {
            if (elements.Count >= maxElements) { truncated = true; return; }
            visited++;
            var info = Describe(element, path, depth);
            if (info is not null && (string.IsNullOrEmpty(query) || info.Matches(query)))
                elements.Add(info.ToJson());
            if (depth >= maxDepth) return;

            var index = 0;
            AutomationElement? child;
            try { child = walker.GetFirstChild(element); } catch { return; }
            while (child is not null)
            {
                Walk(child, path.Length == 0 ? index.ToString() : $"{path}.{index}", depth + 1);
                if (elements.Count >= maxElements) { truncated = true; return; }
                index++;
                try { child = walker.GetNextSibling(child); } catch { break; }
            }
        }

        Walk(root, "", 0);
        return new
        {
            protocolVersion = "clicky.hermes.v1",
            ok = true,
            status = "ok",
            window = new { handle = FormatHandle(window.Handle), title = window.Title, process = window.ProcessName },
            elements,
            visited,
            truncated,
        };
    }

    public object Act(JsonElement? parameters)
    {
        var elementRef = ReadString(parameters, "element")
            ?? throw Error("invalid_request", "element is required (from inspect, like 0x1A2B:0.3.1)");
        var action = ReadString(parameters, "action")
            ?? throw Error("invalid_request", "action is required");
        var value = ReadString(parameters, "value");

        var (handle, path) = ParseElementRef(elementRef);
        var element = ResolvePath(handle, path);
        var current = Describe(element, path, path.Length == 0 ? 0 : path.Count(c => c == '.') + 1)
            ?? throw Error("stale_element", "the element is gone; inspect the window again");

        var expectedName = ReadString(parameters, "expectName");
        var expectedType = ReadString(parameters, "expectControlType");
        if ((expectedName is not null && !string.Equals(expectedName, current.Name, StringComparison.Ordinal)) ||
            (expectedType is not null && !string.Equals(expectedType, current.ControlType, StringComparison.OrdinalIgnoreCase)))
        {
            throw Error("stale_element",
                $"the window changed: {elementRef} is now {current.ControlType} \"{current.Name}\"; inspect the window again");
        }

        if (!current.Enabled && action is not ("read" or "scrollIntoView"))
            throw Error("element_disabled", $"{current.ControlType} \"{current.Name}\" is disabled");

        var done = action switch
        {
            "invoke" => Invoke(element),
            "setValue" => SetValue(element, current, value),
            "toggle" => Pattern<TogglePattern>(element, TogglePattern.Pattern, p => p.Toggle(), "toggle"),
            "select" => Pattern<SelectionItemPattern>(element, SelectionItemPattern.Pattern, p => p.Select(), "select"),
            "expand" => Pattern<ExpandCollapsePattern>(element, ExpandCollapsePattern.Pattern, p => p.Expand(), "expand"),
            "collapse" => Pattern<ExpandCollapsePattern>(element, ExpandCollapsePattern.Pattern, p => p.Collapse(), "collapse"),
            "scrollIntoView" => Pattern<ScrollItemPattern>(element, ScrollItemPattern.Pattern, p => p.ScrollIntoView(), "scrollIntoView"),
            "focus" => Run(() => element.SetFocus(), "focus"),
            "read" => "read",
            _ => throw Error("invalid_request",
                $"unknown action {action}; use invoke, setValue, toggle, select, expand, collapse, scrollIntoView, focus or read"),
        };

        var after = Describe(element, path, 0);
        return new
        {
            protocolVersion = "clicky.hermes.v1",
            ok = true,
            status = "executed",
            action = done,
            element = after?.ToJson(),
            text = action == "read" ? ReadText(element, current) : null,
        };
    }

    // -- actions ----------------------------------------------------------

    private static string Invoke(AutomationElement element)
    {
        // The control's main action, whichever pattern it offers.
        if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
            return Run(() => ((InvokePattern)invoke).Invoke(), "invoke");
        if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
            return Run(() => ((TogglePattern)toggle).Toggle(), "toggle");
        if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select))
            return Run(() => ((SelectionItemPattern)select).Select(), "select");
        if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand))
        {
            var pattern = (ExpandCollapsePattern)expand;
            return pattern.Current.ExpandCollapseState == ExpandCollapseState.Expanded
                ? Run(pattern.Collapse, "collapse")
                : Run(pattern.Expand, "expand");
        }
        throw Error("pattern_unsupported",
            "this control has no UI Automation action; click it on screen instead (look, then act click)");
    }

    private static string SetValue(AutomationElement element, ElementInfo info, string? value)
    {
        if (info.IsPassword)
            throw Error("blocked", "password fields are never filled by Clicky; ask the user to type it");
        if (value is null)
            throw Error("invalid_request", "setValue needs a value");
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
        {
            var valuePattern = (ValuePattern)pattern;
            if (valuePattern.Current.IsReadOnly)
                throw Error("read_only", $"{info.ControlType} \"{info.Name}\" is read-only");
            return Run(() => valuePattern.SetValue(value), "setValue");
        }
        if (element.TryGetCurrentPattern(RangeValuePattern.Pattern, out var range) &&
            double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            return Run(() => ((RangeValuePattern)range).SetValue(number), "setValue");
        }
        throw Error("pattern_unsupported", "this control has no settable value; type into it instead (act focusWindow + typeText)");
    }

    private static string Pattern<T>(AutomationElement element, AutomationPattern id, Action<T> act, string name) where T : BasePattern
    {
        if (!element.TryGetCurrentPattern(id, out var pattern))
            throw Error("pattern_unsupported", $"this control cannot {name}");
        return Run(() => act((T)pattern), name);
    }

    private static string Run(Action action, string name)
    {
        try { action(); }
        catch (ElementNotEnabledException) { throw Error("element_disabled", "the control is disabled"); }
        catch (ElementNotAvailableException) { throw Error("stale_element", "the control is gone; inspect the window again"); }
        catch (InvalidOperationException ex) { throw Error("action_failed", ex.Message); }
        return name;
    }

    private static string? ReadText(AutomationElement element, ElementInfo info)
    {
        if (info.IsPassword) return null;
        try
        {
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out var text))
                return ((TextPattern)text).DocumentRange.GetText(MaxReadLength);
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
                return Clip(((ValuePattern)value).Current.Value, MaxReadLength);
        }
        catch (Exception) { }

        // Containers: the names of what's inside, one per line.
        var builder = new StringBuilder();
        var walker = TreeWalker.ControlViewWalker;
        void Collect(AutomationElement e, int depth)
        {
            if (builder.Length > MaxReadLength || depth > 6) return;
            AutomationElement? child;
            try { child = walker.GetFirstChild(e); } catch { return; }
            while (child is not null && builder.Length <= MaxReadLength)
            {
                try
                {
                    var name = child.Current.Name;
                    if (!string.IsNullOrWhiteSpace(name)) builder.AppendLine(name.Trim());
                }
                catch (ElementNotAvailableException) { }
                Collect(child, depth + 1);
                try { child = walker.GetNextSibling(child); } catch { break; }
            }
        }
        Collect(element, 0);
        return Clip(builder.ToString(), MaxReadLength);
    }

    // -- element description ----------------------------------------------

    private sealed record ElementInfo(
        string Path, int Depth, string ControlType, string Name, string AutomationId, bool Enabled,
        bool Offscreen, bool IsPassword, string? Value, string? Toggle, bool? Selected, string? Expand,
        IReadOnlyList<string> Actions)
    {
        public bool Matches(string query) =>
            Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            AutomationId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            ControlType.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            (Value?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

        public object ToJson() => new
        {
            path = Path,
            depth = Depth,
            controlType = ControlType,
            name = Name,
            automationId = AutomationId.Length > 0 ? AutomationId : null,
            enabled = Enabled,
            offscreen = Offscreen ? true : (bool?)null,
            password = IsPassword ? true : (bool?)null,
            value = Value,
            toggle = Toggle,
            selected = Selected,
            expand = Expand,
            actions = Actions,
        };
    }

    /// <summary>Null when the element vanished, or is an unnamed leaf with nothing to do (noise).</summary>
    private static ElementInfo? Describe(AutomationElement element, string path, int depth)
    {
        try
        {
            var current = element.Current;
            var actions = new List<string>();
            string? value = null, toggle = null, expand = null;
            bool? selected = null;

            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out _)) actions.Add("invoke");
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var v))
            {
                var vp = (ValuePattern)v;
                if (!vp.Current.IsReadOnly) actions.Add("setValue");
                if (!current.IsPassword) value = Clip(vp.Current.Value, MaxValueLength);
            }
            else if (element.TryGetCurrentPattern(RangeValuePattern.Pattern, out var r))
            {
                var rp = (RangeValuePattern)r;
                if (!rp.Current.IsReadOnly) actions.Add("setValue");
                value = rp.Current.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var t))
            {
                actions.Add("toggle");
                toggle = ((TogglePattern)t).Current.ToggleState.ToString().ToLowerInvariant();
            }
            if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var s))
            {
                actions.Add("select");
                selected = ((SelectionItemPattern)s).Current.IsSelected;
            }
            if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var e))
            {
                var state = ((ExpandCollapsePattern)e).Current.ExpandCollapseState;
                if (state != ExpandCollapseState.LeafNode)
                {
                    actions.Add(state == ExpandCollapseState.Expanded ? "collapse" : "expand");
                    expand = state.ToString().ToLowerInvariant();
                }
            }
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out _)) actions.Add("read");

            var name = (current.Name ?? "").Trim();
            if (name.Length > MaxValueLength) name = name[..MaxValueLength] + "…";
            var controlType = current.ControlType.ProgrammaticName.Replace("ControlType.", "");
            if (path.Length > 0 && name.Length == 0 && actions.Count == 0 && value is null)
                return null;

            return new ElementInfo(path, depth, controlType, name, current.AutomationId ?? "", current.IsEnabled,
                current.IsOffscreen, current.IsPassword, value, toggle, selected, expand, actions);
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
    }

    // -- addressing ---------------------------------------------------------

    private static (IntPtr Handle, string Path) ParseElementRef(string elementRef)
    {
        var colon = elementRef.IndexOf(':');
        var handleText = colon < 0 ? elementRef : elementRef[..colon];
        var path = colon < 0 ? "" : elementRef[(colon + 1)..].Trim();
        if (!TryParseHandle(handleText, out var handle))
            throw Error("invalid_request", $"bad element {elementRef}; use the id from inspect, like 0x1A2B:0.3.1");
        return (handle, path);
    }

    private static AutomationElement ResolvePath(IntPtr handle, string path)
    {
        if (!IsWindow(handle))
            throw Error("window_not_found", "that window is closed; list the windows again");
        var element = AutomationElement.FromHandle(handle);
        if (path.Length == 0) return element;

        var walker = TreeWalker.ControlViewWalker;
        foreach (var part in path.Split('.'))
        {
            if (!int.TryParse(part, out var index) || index < 0)
                throw Error("invalid_request", $"bad element path {path}");
            var child = walker.GetFirstChild(element);
            for (var i = 0; i < index && child is not null; i++)
                child = walker.GetNextSibling(child);
            element = child ?? throw Error("stale_element", "the window changed; inspect it again");
        }
        return element;
    }

    private sealed record TopWindow(IntPtr Handle, string Title, string ProcessName, int ProcessId, bool Minimized);

    /// <summary>A handle ("0x1A2B" or decimal), or the first window whose title or process name matches.</summary>
    private static TopWindow ResolveWindow(string? window)
    {
        if (string.IsNullOrWhiteSpace(window))
            throw Error("invalid_request", "window is required (a handle from windows, a title or an app name)");
        var all = TopLevelWindows().Where(w => w.ProcessId != Environment.ProcessId).ToList();
        if (TryParseHandle(window, out var handle) && IsWindow(handle))
            return all.FirstOrDefault(w => w.Handle == handle) ?? new TopWindow(handle, WindowTitle(handle), "", 0, IsIconic(handle));

        var term = window.Trim();
        return all.FirstOrDefault(w => string.Equals(w.ProcessName, term, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(w => string.Equals(w.Title, term, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(w => w.Title.Contains(term, StringComparison.OrdinalIgnoreCase))
            ?? throw Error("window_not_found", $"no open window matches \"{term}\"; list the windows to see what's open");
    }

    private static List<TopWindow> TopLevelWindows()
    {
        var found = new List<TopWindow>();
        var names = new Dictionary<int, string>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero || IsCloaked(hwnd) ||
                (GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOOLWINDOW) != 0) return true;
            var title = WindowTitle(hwnd);
            if (title.Length == 0) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!names.TryGetValue((int)pid, out var processName))
            {
                try { using var p = Process.GetProcessById((int)pid); processName = p.ProcessName; }
                catch { processName = ""; }
                names[(int)pid] = processName;
            }
            found.Add(new TopWindow(hwnd, title, processName, (int)pid, IsIconic(hwnd)));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static bool TryParseHandle(string text, out IntPtr handle)
    {
        text = text.Trim();
        handle = IntPtr.Zero;
        long value;
        var ok = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, null, out value)
            : long.TryParse(text, out value);
        if (!ok || value == 0) return false;
        handle = new IntPtr(value);
        return true;
    }

    private static string FormatHandle(IntPtr handle) => "0x" + handle.ToInt64().ToString("X");

    private static string WindowTitle(IntPtr hwnd)
    {
        var length = GetWindowTextLength(hwnd);
        if (length == 0) return "";
        var builder = new StringBuilder(length + 1);
        GetWindowText(hwnd, builder, builder.Capacity);
        return builder.ToString().Trim();
    }

    private static bool IsCloaked(IntPtr hwnd) =>
        DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    // -- helpers ------------------------------------------------------------

    private static string? Clip(string? text, int max) =>
        text is null ? null : text.Length <= max ? text : text[..max] + "…";

    private static BridgeProtocolException Error(string code, string message) =>
        new(new BridgeProtocolError(code, message, false));

    private static string? ReadString(JsonElement? parameters, string name) =>
        parameters is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? ReadInt(JsonElement? parameters, string name) =>
        parameters is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var v) && v.TryGetInt32(out var i)
            ? i
            : null;

    private const uint GW_OWNER = 4;
    private const int DWMWA_CLOAKED = 14;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x80;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
