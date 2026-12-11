using PortPilot_Project.Linux;

namespace PortPilot.Tests.TestDoubles;

internal sealed class FakeDdcUtilProcess : IDdcUtilProcess
{
    private readonly string _standardOutput;
    private readonly string _standardError;
    private readonly bool _hangUntilKilled;
    private readonly bool _throwNotSupportedOnTreeKill;
    private readonly TaskCompletionSource _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _streamsClosedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task<string>? _stdoutReaderTask;
    private Task<string>? _stderrReaderTask;
    private int _hasExited;
    private int _killCount;
    private int _disposeCount;

    internal FakeDdcUtilProcess(
        int exitCode = 0,
        string standardOutput = "",
        string standardError = "",
        bool hangUntilKilled = false,
        bool deferExit = false,
        bool throwNotSupportedOnTreeKill = false)
    {
        ExitCode = exitCode;
        _standardOutput = standardOutput;
        _standardError = standardError;
        _hangUntilKilled = hangUntilKilled;
        _throwNotSupportedOnTreeKill = throwNotSupportedOnTreeKill;

        if (!hangUntilKilled && !deferExit)
        {
            _hasExited = 1;
            _exitTcs.TrySetResult();
            _streamsClosedTcs.TrySetResult();
        }
    }

    public bool HasExited => Volatile.Read(ref _hasExited) != 0;

    public int ExitCode { get; private set; }

    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TaskCompletionSource<(bool StdoutCompleted, bool StderrCompleted)> Disposed { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal int KillCount => Volatile.Read(ref _killCount);

    internal int DisposeCount => Volatile.Read(ref _disposeCount);

    internal bool? LastKilledEntireProcessTree { get; private set; }

    internal Task<string>? StdoutReaderTask => _stdoutReaderTask;

    internal Task<string>? StderrReaderTask => _stderrReaderTask;

    internal void Complete(int exitCode = 0)
    {
        ExitCode = exitCode;
        Interlocked.Exchange(ref _hasExited, 1);
        _streamsClosedTcs.TrySetResult();
        _exitTcs.TrySetResult();
    }

    public Task<string> ReadStandardOutputAsync()
    {
        _stdoutReaderTask = ReadStreamAfterCloseAsync(_standardOutput);
        return _stdoutReaderTask;
    }

    public Task<string> ReadStandardErrorAsync()
    {
        _stderrReaderTask = ReadStreamAfterCloseAsync(_standardError);
        return _stderrReaderTask;
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken)
    {
        var exitTask = _exitTcs.Task.WaitAsync(cancellationToken);
        Started.TrySetResult();
        return exitTask;
    }

    public void Kill(bool entireProcessTree)
    {
        Interlocked.Increment(ref _killCount);
        LastKilledEntireProcessTree = entireProcessTree;

        if (entireProcessTree && _throwNotSupportedOnTreeKill)
            throw new NotSupportedException("Process tree kill is not supported by this fake.");

        Interlocked.Exchange(ref _hasExited, 1);
        _streamsClosedTcs.TrySetResult();
        _exitTcs.TrySetResult();
    }

    public void Dispose()
    {
        var stdoutCompleted = _stdoutReaderTask?.IsCompleted == true;
        var stderrCompleted = _stderrReaderTask?.IsCompleted == true;
        Interlocked.Increment(ref _disposeCount);
        if (!_hangUntilKilled)
        {
            _streamsClosedTcs.TrySetResult();
            _exitTcs.TrySetResult();
        }

        Disposed.TrySetResult((stdoutCompleted, stderrCompleted));
    }

    private async Task<string> ReadStreamAfterCloseAsync(string content)
    {
        await _streamsClosedTcs.Task.ConfigureAwait(false);
        return content;
    }
}
