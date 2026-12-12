using PortPilot_Project.Linux;

namespace PortPilot.Tests.TestDoubles;

internal sealed class FakeUdevMonitorProcess : IUdevMonitorProcess
{
    private readonly TaskCompletionSource _exit =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _hangUntilKilled;

    internal FakeUdevMonitorProcess(
        string standardOutput = "",
        string standardError = "",
        int exitCode = 0,
        bool hangUntilKilled = false)
    {
        _hangUntilKilled = hangUntilKilled;
        ExitCode = exitCode;
        var streamEnd = hangUntilKilled ? _exit.Task : Task.CompletedTask;
        StandardOutput = new ProcessReader(standardOutput, streamEnd);
        StandardError = new ProcessReader(standardError, streamEnd);
    }

    public TextReader StandardOutput { get; }

    public TextReader StandardError { get; }

    public bool HasExited => _exit.Task.IsCompleted;

    public int ExitCode { get; }

    internal TaskCompletionSource WaitStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal bool ReadersFinishedBeforeDisposal { get; private set; }

    internal int KillCount { get; private set; }

    internal int WaitForExitCount { get; private set; }

    internal int DisposeCount { get; private set; }

    internal void MarkExited()
        => _exit.TrySetResult();

    public void Kill(bool entireProcessTree)
    {
        Assert.True(entireProcessTree);
        KillCount++;
        MarkExited();
    }

    public bool WaitForExit(TimeSpan timeout)
    {
        WaitForExitCount++;
        MarkExited();
        return true;
    }

    public Task WaitForExitAsync()
    {
        WaitStarted.TrySetResult();
        if (!_hangUntilKilled)
            MarkExited();
        return _exit.Task;
    }

    public void Dispose()
    {
        ReadersFinishedBeforeDisposal =
            ((ProcessReader)StandardOutput).Finished && ((ProcessReader)StandardError).Finished;
        StandardOutput.Dispose();
        StandardError.Dispose();
        DisposeCount++;
    }

    private sealed class ProcessReader(string content, Task streamEnd) : StringReader(content)
    {
        internal bool Finished { get; private set; }

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            var line = await base.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                await streamEnd;
                Finished = true;
            }
            return line;
        }

        public override async Task<string> ReadToEndAsync(CancellationToken cancellationToken)
        {
            await streamEnd;
            Finished = true;
            return await base.ReadToEndAsync(cancellationToken);
        }
    }
}
