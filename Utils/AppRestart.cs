using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;

namespace PortPilot_Project.Utils;

public static class AppRestart
{
    /// <summary>
    /// Relaunch the current executable directly before shutting down this instance.
    /// </summary>
    public static void RestartApplication()
        => RestartApplication(Environment.ProcessPath, Process.Start, Shutdown);

    /// <summary>
    /// Release the child process handle before shutdown and stay open if launch fails.
    /// </summary>
    internal static void RestartApplication(
        string? processPath, Func<ProcessStartInfo, IDisposable?> start, Action shutdown)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processPath);
        var process = start(new ProcessStartInfo
        {
            FileName = processPath,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException();
        process.Dispose();
        shutdown();
    }

    private static void Shutdown()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
        else
            Environment.Exit(0);
    }

    public static bool TryRestart()
    {
        try
        {
            RestartApplication();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
