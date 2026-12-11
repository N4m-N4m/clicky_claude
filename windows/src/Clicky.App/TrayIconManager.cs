using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using Hardcodet.Wpf.TaskbarNotification;

namespace Clicky.App;

/// <summary>
/// Represents a (provider, model) pair for the tray Model submenu.
/// </summary>
public sealed class ModelMenuEntry
{
    public string Provider { get; init; } = "";
    public string Model { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public bool IsEnabled { get; init; } = true;
    public string? DisabledTooltip { get; init; }
}

/// <summary>
/// Event args for when the user selects a model from the tray submenu.
/// </summary>
public sealed class ModelSelectedEventArgs : EventArgs
{
    public string Provider { get; }
    public string Model { get; }

    public ModelSelectedEventArgs(string provider, string model)
    {
        Provider = provider;
        Model = model;
    }
}

/// <summary>
/// Event args for a local overlay calibration request from the tray menu.
/// </summary>
public sealed class OverlayTestRequestedEventArgs : EventArgs
{
    public string PresetId { get; }

    public OverlayTestRequestedEventArgs(string presetId)
    {
        PresetId = presetId;
    }
}

/// <summary>
/// Manages the system tray icon, context menu, and left-click events.
/// Mirrors the Mac MenuBarPanelManager status item behavior.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly TaskbarIcon _trayIcon;
    private bool _disposed;
    private MenuItem? _modelSubmenu;

    /// <summary>
    /// Raised when the user left-clicks the tray icon.
    /// The Companion layer subscribes to this to toggle the control panel.
    /// </summary>
    public event EventHandler? TrayIconClicked;
    public event EventHandler? AskRequested;
    public event EventHandler? StopTasksRequested;
    public event EventHandler? MarkScreenRequested;
    public event EventHandler? GuideRequested;
    public event EventHandler? TaskResultsRequested;
    public event EventHandler? CheckForUpdatesRequested;

    /// <summary>A short notification from the tray icon (task finished, etc.).</summary>
    public void ShowNotification(string title, string message, bool isError = false) =>
        _trayIcon.ShowBalloonTip(title, message, isError ? BalloonIcon.Warning : BalloonIcon.Info);

    /// <summary>Raised when the user clicks Settings... in the context menu.</summary>
    public event EventHandler? SettingsClicked;

    /// <summary>Raised when the user clicks a model in the Model submenu.</summary>
    public event EventHandler<ModelSelectedEventArgs>? ModelSelected;

    /// <summary>Raised when the user clicks 'Test Overlay' in the context menu.</summary>
    public event EventHandler<OverlayTestRequestedEventArgs>? OverlayTestRequested;

    /// <summary>Raised when the user opens the desktop pointing smoke fixture.</summary>
    public event EventHandler? DesktopSmokeTestRequested;

    /// <summary>Raised when the user runs provider timing diagnostics.</summary>
    public event EventHandler? ProviderTimingDiagnosticsRequested;

    public TrayIconManager()
    {
        _trayIcon = new TaskbarIcon
        {
            Icon = CreateDefaultIcon(),
            ToolTipText = $"Clicky Claude {VersionInfo.Current}",
            ContextMenu = BuildContextMenu(),
        };

        _trayIcon.TrayLeftMouseUp += OnTrayLeftClick;
    }

    private void OnTrayLeftClick(object sender, RoutedEventArgs e)
    {
        TrayIconClicked?.Invoke(this, EventArgs.Empty);
    }

    private MenuItem? _askItem;

    /// <summary>The app's menu row style, set on every row: submenu popups don't inherit the menu's resources.</summary>
    private static Style? RowStyle => Application.Current?.TryFindResource("ClickyMenuItem") as Style;

    private static MenuItem Row(string header) => new() { Header = header, Style = RowStyle };

    /// <summary>
    /// The tray menu, in the app's own menu style (same surface, rows and highlight as the
    /// right-click menu), grouped by how often each is used: the ways to reach Clicky first,
    /// then model and settings, then tasks, then the tools for checking the app, then quit.
    /// </summary>
    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        if (Application.Current?.TryFindResource("ClickyMenu") is Style style) menu.Style = style;

        MenuItem Item(string header, Action click, string? gesture = null)
        {
            var item = Row(header);
            item.InputGestureText = gesture ?? "";
            item.Click += (_, _) => click();
            return item;
        }

        menu.Items.Add(Item("Open Clicky Claude", () => TrayIconClicked?.Invoke(this, EventArgs.Empty)));
        _askItem = Item("Ask…", () => AskRequested?.Invoke(this, EventArgs.Empty), ShortcutText("Ctrl + Alt"));
        menu.Items.Add(_askItem);
        menu.Items.Add(Item("Guide me…", () => GuideRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(Item("Mark the screen…", () => MarkScreenRequested?.Invoke(this, EventArgs.Empty), "AltGr + Right Win"));
        menu.Items.Add(new Separator());

        _modelSubmenu = Row("Model");
        menu.Items.Add(_modelSubmenu);
        menu.Items.Add(Item("Settings…", () => SettingsClicked?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(new Separator());

        menu.Items.Add(Item("Task results", () => TaskResultsRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(Item("Stop tasks", () => StopTasksRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(new Separator());

        // Checking the app itself: used when something misbehaves, so tucked into one submenu.
        var diagnostics = Row("Diagnostics");
        diagnostics.Items.Add(BuildOverlayTestSubmenu());
        diagnostics.Items.Add(Item("Desktop smoke test", () => DesktopSmokeTestRequested?.Invoke(this, EventArgs.Empty)));
        diagnostics.Items.Add(Item("Provider timing", () => ProviderTimingDiagnosticsRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(diagnostics);
        menu.Items.Add(new Separator());

        var version = Row($"Clicky Claude {VersionInfo.Current}");
        version.IsEnabled = false;
        menu.Items.Add(version);
        menu.Items.Add(Item("Check for updates", () => CheckForUpdatesRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(Item("Quit", () => Application.Current.Shutdown()));
        return menu;
    }

    private static string ShortcutText(string chord) => $"Right Win / {chord} + Space";

    /// <summary>Shows the chosen talk chord in Ask's shortcut (Settings → Shortcuts).</summary>
    public void SetTalkChord(string chordDisplay)
    {
        if (_askItem is not null) _askItem.InputGestureText = ShortcutText(chordDisplay);
    }

    private MenuItem BuildOverlayTestSubmenu()
    {
        var parent = Row("Test overlay");

        AddOverlayTestItem(parent, "Center", "center");
        AddOverlayTestItem(parent, "Top Left", "top-left");
        AddOverlayTestItem(parent, "Top Right", "top-right");
        AddOverlayTestItem(parent, "Bottom Left", "bottom-left");
        AddOverlayTestItem(parent, "Bottom Right", "bottom-right");
        AddOverlayTestItem(parent, "Upper Mid", "upper-mid");
        AddOverlayTestItem(parent, "Lower Mid", "lower-mid");
        AddOverlayTestItem(parent, "Left Mid", "left-mid");
        AddOverlayTestItem(parent, "Right Mid", "right-mid");
        AddOverlayTestItem(parent, "Mouse Position", "mouse");

        return parent;
    }

    private void AddOverlayTestItem(MenuItem parent, string header, string presetId)
    {
        var item = Row(header);
        item.Tag = presetId;
        item.Click += OnOverlayTestItemClicked;
        parent.Items.Add(item);
    }

    private void OnOverlayTestItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string presetId })
        {
            OverlayTestRequested?.Invoke(this, new OverlayTestRequestedEventArgs(presetId));
        }
    }

    /// <summary>
    /// Rebuilds the Model submenu items. Call after startup and after settings change.
    /// </summary>
    public void UpdateModelMenu(IReadOnlyList<ModelMenuEntry> entries, string activeProvider, string activeModel)
    {
        if (_modelSubmenu is null) return;

        _modelSubmenu.Items.Clear();

        foreach (var entry in entries)
        {
            bool isActive = entry.Provider == activeProvider && entry.Model == activeModel;
            var item = new MenuItem
            {
                Style = RowStyle,
                Header = entry.DisplayName,
                IsChecked = isActive, // the menu style shows an accent tick
                IsEnabled = entry.IsEnabled,
                Tag = entry,
            };

            if (!entry.IsEnabled && entry.DisabledTooltip is not null)
            {
                item.ToolTip = entry.DisabledTooltip;
            }

            item.Click += OnModelItemClicked;
            _modelSubmenu.Items.Add(item);
        }
    }

    private void OnModelItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: ModelMenuEntry entry })
        {
            ModelSelected?.Invoke(this, new ModelSelectedEventArgs(entry.Provider, entry.Model));
        }
    }

    public void HideOpenPopups()
    {
        if (_trayIcon.ContextMenu is { } menu)
        {
            menu.IsOpen = false;
        }
    }

    /// <summary>
    /// The tray icon: Clicky Claude's spark (Assets/clicky-tray.ico, made by windows/assets/make_mark.py)
    /// at the size Windows draws tray icons at this DPI.
    /// </summary>
    private static Icon CreateDefaultIcon()
    {
        var size = Math.Max(16, GetSystemMetrics(SmallIconWidth));
        try
        {
            // Named with its assembly, so it resolves from tests and tools that host this class too.
            var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Clicky.App;component/Assets/clicky-tray.ico"));
            if (resource is null) return SystemIcons.Application;
            using var stream = resource.Stream;
            return new Icon(stream, new System.Drawing.Size(size, size));
        }
        catch (System.IO.IOException)
        {
            return SystemIcons.Application;
        }
    }

    private const int SmallIconWidth = 49; // SM_CXSMICON

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _trayIcon.TrayLeftMouseUp -= OnTrayLeftClick;
        _trayIcon.Dispose();
    }
}
