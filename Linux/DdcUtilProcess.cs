using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace PortPilot_Project.Linux;

/// <summary>
/// Represent the completed output of a zero-exit <c>ddcutil</c> invocation.
/// </summary>
internal sealed record DdcCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError);

/// <summary>
/// Report a nonzero exit from <c>ddcutil</c> while preserving exit code and stream output.
/// </summary>
public sealed class DdcCommandException : Exception
{
    /// <summary>
    /// Initialize a <c>ddcutil</c> failure exception with exit metadata.
    /// </summary>
    /// <param name="exitCode">Provide the nonzero process exit code.</param>
    /// <param name="standardOutput">Provide captured standard output text.</param>
    /// <param name="standardError">Provide captured standard error text.</param>
    /// <param name="message">Provide the formatted error message.</param>
    public DdcCommandException(
        int exitCode,
        string standardOutput,
        string standardError,
        string message)
        : base(message)
    {
        ExitCode = exitCode;
        StandardOutput = standardOutput ?? string.Empty;
        StandardError = standardError ?? string.Empty;
    }

    /// <summary>
    /// Return the nonzero exit code reported by <c>ddcutil</c>.
    /// </summary>
    public int ExitCode { get; }

    /// <summary>
    /// Return the captured standard output stream text.
    /// </summary>
    public string StandardOutput { get; }

    /// <summary>
    /// Return the captured standard error stream text.
    /// </summary>
    public string StandardError { get; }
}

/// <summary>
/// Provide the process operations required for bounded <c>ddcutil</c> command execution.
/// </summary>
internal interface IDdcUtilProcess : IDisposable
{
    bool HasExited { get; }

    int ExitCode { get; }

    Task<string> ReadStandardOutputAsync();

    Task<string> ReadStandardErrorAsync();

    Task WaitForExitAsync(CancellationToken cancellationToken);

    void Kill(bool entireProcessTree);
}

/// <summary>
/// Adapt a system <c>ddcutil</c> child process built with <see cref="ProcessStartInfo.ArgumentList"/>.
/// </summary>
internal sealed class DdcUtilProcess : IDdcUtilProcess
{
    private readonly Process _process;

    private DdcUtilProcess(Process process)
    {
        _process = process;
    }

    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    public int ExitCode => _process.ExitCode;

    /// <summary>
    /// Start <c>ddcutil</c> with discrete arguments and redirected output streams.
    /// </summary>
    /// <param name="arguments">Provide individual command-line tokens for <c>ddcutil</c>.</param>
    /// <returns>Return the started process adapter.</returns>
    internal static IDdcUtilProcess Start(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo
        {
            FileName = "ddcutil",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Failed to start ddcutil.");

            return new DdcUtilProcess(process);
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    public Task<string> ReadStandardOutputAsync()
        => _process.StandardOutput.ReadToEndAsync();

    public Task<string> ReadStandardErrorAsync()
        => _process.StandardError.ReadToEndAsync();

    public Task WaitForExitAsync(CancellationToken cancellationToken)
        => _process.WaitForExitAsync(cancellationToken);

    public void Kill(bool entireProcessTree)
        => _process.Kill(entireProcessTree);

    public void Dispose()
        => _process.Dispose();
}
