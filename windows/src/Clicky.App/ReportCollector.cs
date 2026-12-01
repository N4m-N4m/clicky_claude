using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>A Clicky window that can describe its own state for a report (layout, page, step…).</summary>
internal interface IReportState
{
    IEnumerable<KeyValuePair<string, string>> ReportState();
}

/// <summary>
/// Gathers the context of a right-click for an <see cref="IssueReport"/>: the
/// control chain with source files, the window's state, a screenshot of the
/// window with the clicked control outlined, and the build.
/// </summary>
internal static class ReportCollector
{
    private const int MaxChain = 10;
    private const int MaxText = 80;

    /// <summary>The repo root when Clicky runs from a checkout (bin\Debug\…), else null.</summary>
    public static string? RepoRoot { get; } = FindRepoRoot();

    private static string? FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "windows", "src", "Clicky.App"))) return dir.FullName;
        return null;
    }

    /// <summary>
    /// From the clicked element up to its window, the elements a developer would
    /// recognise: named ones, controls, and every view (with its .xaml file).
    /// Template parts are skipped (they're the control's insides, not the UI).
    /// </summary>
    public static IReadOnlyList<ReportElement> Chain(DependencyObject source)
    {
        var chain = new List<ReportElement>();
        var first = true;
        for (var node = source; node is not null && chain.Count < MaxChain; node = Parent(node))
        {
            if (node is not FrameworkElement fe) continue;
            var isView = fe is UserControl or Window;
            var named = fe.Name.Length > 0 || AutomationProperties.GetAutomationId(fe).Length > 0;
            var isControl = fe is Control;
            var inTemplate = fe.TemplatedParent is not null;
            if (!first && (inTemplate || !(isView || named || isControl))) continue;
            first = false;

            var automationId = AutomationProperties.GetAutomationId(fe);
            chain.Add(new ReportElement(
                fe.GetType().Name,
                fe.Name.Length > 0 ? fe.Name : null,
                automationId.Length > 0 ? automationId : null,
                TextOf(fe),
                isView ? SourceFileFor(fe.GetType()) : null));
            if (fe is Window) break;
        }
        return chain;
    }

    /// <summary>The control the outline goes around: the innermost control or named element, else the source.</summary>
    public static FrameworkElement? Target(DependencyObject source)
    {
        FrameworkElement? fallback = null;
        for (var node = source; node is not null; node = Parent(node))
        {
            if (node is not FrameworkElement fe) continue;
            fallback ??= fe;
            if (fe is Window) break;
            if (fe.TemplatedParent is null && (fe is Control || fe.Name.Length > 0)) return fe;
        }
        return fallback;
    }

    /// <summary>What the clicked control shows, when it says something useful about which one it is.</summary>
    public static string? DataOf(DependencyObject source, Window window)
    {
        for (var node = source; node is not null; node = Parent(node))
        {
            if (node is not FrameworkElement fe) continue;
            if (fe.DataContext is null || ReferenceEquals(fe.DataContext, window.DataContext)) return null;
            var data = fe.DataContext;
            var type = data.GetType();
            var label = new[] { "Prompt", "Title", "Name", "Label" }
                .Select(p => type.GetProperty(p, BindingFlags.Public | BindingFlags.Instance)?.GetValue(data) as string)
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            return label is null ? type.Name : $"{type.Name} “{Clip(label)}”";
        }
        return null;
    }

    /// <summary>"windows/src/Clicky.App/IslandWindow.xaml" for a view type, when the file is known.</summary>
    public static string? SourceFileFor(Type type)
    {
        if (type.Assembly != typeof(ReportCollector).Assembly) return null;
        const string folder = "windows/src/Clicky.App/";
        if (RepoRoot is null) return folder + type.Name + ".xaml";
        var path = Path.Combine(RepoRoot, "windows", "src", "Clicky.App", type.Name + ".xaml");
        return File.Exists(path) ? folder + type.Name + ".xaml" : null;
    }

    /// <summary>
    /// The window as it looks, with <paramref name="target"/> outlined in red. Rendered
    /// from the visual tree, so it works for windows hidden from screen capture.
    /// </summary>
    public static byte[]? Screenshot(Window window, FrameworkElement? target)
    {
        try
        {
            var width = window.ActualWidth;
            var height = window.ActualHeight;
            if (width < 1 || height < 1) return null;
            var dpi = VisualTreeHelper.GetDpi(window);
            var pixelWidth = (int)Math.Ceiling(width * dpi.DpiScaleX);
            var pixelHeight = (int)Math.Ceiling(height * dpi.DpiScaleY);

            // The window itself, in its own coordinates: a brush of the content would be
            // offset by effect bounds (the cards' drop shadows) and crop the picture.
            var window1 = new RenderTargetBitmap(pixelWidth, pixelHeight, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            window1.Render(window);

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawImage(window1, new Rect(0, 0, width, height));
                if (target is not null && target != window && target.IsVisible && window.IsAncestorOf(target))
                {
                    var bounds = target.TransformToAncestor(window).TransformBounds(new Rect(target.RenderSize));
                    bounds.Inflate(3, 3);
                    dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30)), 2), bounds, 4, 4);
                }
            }

            var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }
        catch (Exception ex)
        {
            DebugLog.Write("[REPORT] screenshot failed", ex);
            return null;
        }
    }

    /// <summary>The build: version, git commit and branch when run from a checkout, OS and runtime.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> EnvironmentInfo()
    {
        var info = new List<KeyValuePair<string, string>>();
        var assembly = typeof(ReportCollector).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "?";
        info.Add(new("Clicky version", version));
        if (RepoRoot is not null && GitHead(RepoRoot) is { } head) info.Add(new("Git", head));
        info.Add(new("Running from", AppContext.BaseDirectory.TrimEnd('\\')));
        info.Add(new("Windows", Environment.OSVersion.VersionString));
        info.Add(new(".NET", Environment.Version.ToString()));
        return info;
    }

    /// <summary>"feature/x @ 0073fa4", read from .git without running git. Null when unreadable.</summary>
    private static string? GitHead(string repo)
    {
        try
        {
            var git = Path.Combine(repo, ".git");
            var head = File.ReadAllText(Path.Combine(git, "HEAD")).Trim();
            if (!head.StartsWith("ref: ", StringComparison.Ordinal)) return head[..Math.Min(7, head.Length)];
            var reference = head[5..];
            var branch = reference.Replace("refs/heads/", "");
            var loose = Path.Combine(git, reference.Replace('/', Path.DirectorySeparatorChar));
            var commit = File.Exists(loose)
                ? File.ReadAllText(loose).Trim()
                : File.ReadLines(Path.Combine(git, "packed-refs")).FirstOrDefault(l => l.EndsWith(" " + reference))?.Split(' ')[0];
            return commit is { Length: >= 7 } ? $"{branch} @ {commit[..7]}" : branch;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TextOf(FrameworkElement fe)
    {
        // Icon buttons show a glyph; their accessible name says what they are.
        if (fe is not PasswordBox && AutomationProperties.GetName(fe) is { Length: > 0 } accessible) return Clip(accessible);
        var text = fe switch
        {
            PasswordBox => null, // never
            TextBox box => box.Text,
            TextBlock block => block.Text,
            HeaderedContentControl { Header: string header } => header,
            ContentControl { Content: string content } => content,
            ContentControl { Content: TextBlock inner } => inner.Text,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : Clip(text);
    }

    private static string Clip(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= MaxText ? line : line[..(MaxText - 1)] + "…";
    }

    private static DependencyObject? Parent(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node)
            : LogicalTreeHelper.GetParent(node);
}
