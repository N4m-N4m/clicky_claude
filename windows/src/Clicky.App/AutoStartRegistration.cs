using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace Clicky.App;

/// <summary>
/// Registers the app in HKCU\Software\Microsoft\Windows\CurrentVersion\Run
/// so it launches at user login. Mirrors SMAppService.mainApp.register() on macOS.
/// </summary>
public static class AutoStartRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "Clicky";

    /// <summary>
    /// Registers the app for auto-start on first launch, and repairs an entry that
    /// points at something that isn't Clicky (a tool that hosted the app's code, such
    /// as a design-render or test runner, once claimed it) or at an exe that is gone.
    /// Only Clicky.App.exe itself ever writes the entry.
    /// </summary>
    public static void EnsureRegistered()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (!IsClickyExe(exePath)) return;

            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;

            var existing = (key.GetValue(AppName) as string)?.Trim().Trim('"');
            if (IsClickyExe(existing) && System.IO.File.Exists(existing)) return;

            key.SetValue(AppName, $"\"{exePath}\"");
        }
        catch (Exception ex)
        {
            // Non-critical: log but don't block startup.
            Debug.WriteLine($"Failed to register auto-start: {ex.Message}");
        }
    }

    internal static bool IsClickyExe(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        string.Equals(System.IO.Path.GetFileName(path), "Clicky.App.exe", StringComparison.OrdinalIgnoreCase);
}
