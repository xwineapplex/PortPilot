using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace PortPilot_Project.Linux;

/// <summary>
/// Provide the process operations required by the Linux USB watcher.
/// </summary>
internal interface IUdevMonitorProcess : IDisposable
{
    TextReader StandardOutput { get; }

    TextReader StandardError { get; }

    bool HasExited { get; }

    int ExitCode { get; }

    Task WaitForExitAsync();

    void Kill(bool entireProcessTree);

    bool WaitForExit(TimeSpan timeout);
}

/// <summary>
/// Adapt a system process for Linux USB monitoring and device enumeration.
/// </summary>
internal sealed class UdevMonitorProcess : IUdevMonitorProcess
{
    private readonly Process _process;

    private UdevMonitorProcess(Process process)
    {
        _process = process;
    }

    public TextReader StandardOutput => _process.StandardOutput;

    public TextReader StandardError => _process.StandardError;

    public bool HasExited => _process.HasExited;

    public int ExitCode => _process.ExitCode;

    /// <summary>
    /// Start <c>udevadm monitor</c> with redirected output streams.
    /// </summary>
    internal static IUdevMonitorProcess Start()
        => Start(CreateStartInfo("monitor", "--udev", "--subsystem-match=usb", "--property"));

    /// <summary>
    /// Build an isolated argument list for a redirected <c>udevadm</c> command.
    /// </summary>
    internal static ProcessStartInfo CreateStartInfo(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "udevadm",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        return startInfo;
    }

    /// <summary>
    /// Start the configured <c>udevadm</c> process and release resources on failure.
    /// </summary>
    internal static IUdevMonitorProcess Start(ProcessStartInfo startInfo)
    {
        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Failed to start udevadm.");

            return new UdevMonitorProcess(process);
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    public void Kill(bool entireProcessTree)
        => _process.Kill(entireProcessTree);

    public bool WaitForExit(TimeSpan timeout)
        => _process.WaitForExit(timeout);

    public Task WaitForExitAsync()
        => _process.WaitForExitAsync();

    public void Dispose()
        => _process.Dispose();
}
