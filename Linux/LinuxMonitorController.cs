using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PortPilot_Project.Abstractions;
using PortPilot_Project.Properties;

namespace PortPilot_Project.Linux;

/// <summary>
/// Detect Linux DDC/CI monitors and execute bounded, per-bus serialized <c>ddcutil</c> commands.
/// </summary>
/// <remarks>
/// Queue newer input-source commands behind the active command on the same I2C bus while coalescing
/// redundant requests for the same bus and input source; run commands for distinct buses in parallel.
/// </remarks>
public sealed class LinuxMonitorController : IMonitorController
{
    internal static readonly TimeSpan DefaultDetectTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan DefaultSetInputTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProcessCleanupTimeout = TimeSpan.FromSeconds(2);
    private static readonly Regex I2cBusPattern = new(@"i2c-(\d+)", RegexOptions.Compiled);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _detectGate = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly CancellationToken _shutdownToken;
    private readonly Dictionary<string, BusQueueState> _busQueues = new(StringComparer.Ordinal);
    private readonly Func<IReadOnlyList<string>, IDdcUtilProcess> _startProcess;
    private readonly bool _isSupported;
    private readonly TimeSpan _detectTimeout;
    private readonly TimeSpan _setInputTimeout;

    private int _activeOperations;
    private bool _disposed;
    private bool _primitivesDisposed;

    /// <summary>
    /// Initialize a Linux monitor controller with conservative default <c>ddcutil</c> timeouts.
    /// </summary>
    public LinuxMonitorController()
        : this(
            DdcUtilProcess.Start,
            OperatingSystem.IsLinux(),
            DefaultDetectTimeout,
            DefaultSetInputTimeout)
    {
    }

    internal LinuxMonitorController(
        Func<IReadOnlyList<string>, IDdcUtilProcess> startProcess,
        bool isSupported = true,
        TimeSpan? detectTimeout = null,
        TimeSpan? setInputTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(startProcess);

        var resolvedDetectTimeout = detectTimeout ?? DefaultDetectTimeout;
        var resolvedSetInputTimeout = setInputTimeout ?? DefaultSetInputTimeout;
        if (resolvedDetectTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(detectTimeout));
        if (resolvedSetInputTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(setInputTimeout));

        _startProcess = startProcess;
        _isSupported = isSupported;
        _detectTimeout = resolvedDetectTimeout;
        _setInputTimeout = resolvedSetInputTimeout;
        _shutdownToken = _shutdownCts.Token;
    }

    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
                return _disposed;
        }
    }

    internal bool ArePrimitivesDisposed
    {
        get
        {
            lock (_gate)
                return _primitivesDisposed;
        }
    }

    /// <summary>
    /// Enumerate DDC/CI-capable monitors reported by <c>ddcutil detect</c>.
    /// </summary>
    /// <param name="cancellationToken">Observe cancellation while detecting monitors.</param>
    /// <returns>Return the detected monitors with normalized I2C bus identifiers.</returns>
    public async Task<IReadOnlyList<MonitorInfo>> GetMonitorsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (!_isSupported)
            return Array.Empty<MonitorInfo>();

        AcquireActiveOperation();
        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _shutdownToken);

            await _detectGate.WaitAsync(waitCts.Token).ConfigureAwait(false);
            try
            {
                var result = await ExecuteDdcCommandAsync(
                        ["detect"],
                        _detectTimeout,
                        cancellationToken)
                    .ConfigureAwait(false);

                return ParseDetectOutput(result.StandardOutput);
            }
            finally
            {
                _detectGate.Release();
            }
        }
        finally
        {
            ReleaseActiveOperation();
        }
    }

    /// <summary>
    /// Switch the specified Linux I2C monitor bus to the requested VCP 0x60 input source.
    /// </summary>
    /// <param name="monitorId">Provide the numeric Linux I2C bus identifier.</param>
    /// <param name="sourceCode">Provide the DDC/CI VCP 0x60 input source code.</param>
    /// <param name="cancellationToken">Observe cancellation while queued or executing.</param>
    public Task SetInputSourceAsync(
        string monitorId,
        ushort sourceCode,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (!_isSupported)
            return Task.CompletedTask;

        var normalizedBus = ValidateAndNormalizeBusAddress(monitorId);
        return EnqueueOrCoalesceSetInputAsync(normalizedBus, sourceCode, cancellationToken);
    }

    /// <summary>
    /// Validate a Linux runtime I2C bus number and return its canonical base-10 representation.
    /// </summary>
    internal static string ValidateAndNormalizeBusAddress(string monitorId)
    {
        if (string.IsNullOrEmpty(monitorId)
            || !int.TryParse(monitorId, NumberStyles.None, CultureInfo.InvariantCulture, out var busNumber)
            || busNumber < 0)
        {
            throw new ArgumentException(Resources.Msg_Error_InvalidMonitorIdFormat, nameof(monitorId));
        }

        return busNumber.ToString(CultureInfo.InvariantCulture);
    }

    internal static IReadOnlyList<MonitorInfo> ParseDetectOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return Array.Empty<MonitorInfo>();

        var result = new List<MonitorInfo>();
        var lines = output.Split('\n');
        string? currentDisplay = null;
        string? currentModel = null;
        string? currentBus = null;

        void FlushCurrent()
        {
            if (currentDisplay is not null && currentBus is not null)
                result.Add(new MonitorInfo(currentBus, currentModel ?? $"Display {currentDisplay}"));

            currentDisplay = null;
            currentModel = null;
            currentBus = null;
        }

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Display ", StringComparison.Ordinal))
            {
                FlushCurrent();
                currentDisplay = trimmed["Display ".Length..].Trim();
            }
            else if (trimmed.StartsWith("Invalid display", StringComparison.Ordinal))
            {
                FlushCurrent();
            }
            else if (currentDisplay is not null && trimmed.StartsWith("I2C bus:", StringComparison.Ordinal))
            {
                var parts = trimmed.Split(':', 2);
                if (parts.Length == 2)
                {
                    var match = I2cBusPattern.Match(parts[1].Trim());
                    if (match.Success
                        && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var bus))
                    {
                        currentBus = bus.ToString(CultureInfo.InvariantCulture);
                    }
                }
            }
            else if (currentDisplay is not null && trimmed.StartsWith("Model:", StringComparison.Ordinal))
            {
                var parts = trimmed.Split(':', 2);
                if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    currentModel = parts[1].Trim();
            }
        }

        FlushCurrent();
        return result;
    }

    internal async Task<DdcCommandResult> ExecuteDdcCommandAsync(
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _shutdownToken,
            timeoutCts.Token);

        using var process = _startProcess(arguments);
        var stdoutTask = process.ReadStandardOutputAsync();
        var stderrTask = process.ReadStandardErrorAsync();

        string stdout;
        string stderr;
        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            stdout = await stdoutTask.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            stderr = await stderrTask.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await TerminateAndDrainAsync(process, stdoutTask, stderrTask).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);

            if (_shutdownToken.IsCancellationRequested)
                throw new OperationCanceledException(_shutdownToken);

            throw new TimeoutException(string.Format(
                CultureInfo.CurrentUICulture,
                Resources.Msg_Error_DdcutilTimedOut,
                timeout.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture)));
        }

        var exitCode = process.ExitCode;
        if (exitCode != 0)
        {
            throw new DdcCommandException(
                exitCode,
                stdout,
                stderr,
                string.Format(
                    CultureInfo.CurrentUICulture,
                    Resources.Msg_Error_DdcutilExited,
                    exitCode,
                    stderr.Trim()));
        }

        return new DdcCommandResult(exitCode, stdout, stderr);
    }

    /// <summary>
    /// Cancel active or queued DDC operations and dispose synchronization primitives.
    /// </summary>
    public void Dispose()
    {
        DdcWorkItem[] queuedItemsToCancel;

        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _activeOperations++;
            queuedItemsToCancel = _busQueues.Values
                .SelectMany(static q => q.PendingItems)
                .ToArray();

            foreach (var queue in _busQueues.Values)
            {
                queue.PendingItems.Clear();
                queue.TailPendingItem = null;
            }
        }

        try
        {
            _shutdownCts.Cancel();

            foreach (var item in queuedItemsToCancel)
            {
                item.CancelForShutdown(_gate, _shutdownToken);
                item.DisposeExecutionResources();
            }
        }
        finally
        {
            ReleaseActiveOperation();
        }
    }

    private Task EnqueueOrCoalesceSetInputAsync(
        string normalizedBus,
        ushort sourceCode,
        CancellationToken cancellationToken)
    {
        BusQueueState busState;
        Task waiterTask;
        var startPump = false;

        lock (_gate)
        {
            ThrowIfDisposed();

            if (!_busQueues.TryGetValue(normalizedBus, out busState!))
            {
                busState = new BusQueueState();
                _busQueues[normalizedBus] = busState;
            }

            if (busState.PendingItems.Count > 0
                && busState.TailPendingItem is { } tail
                && tail.SourceCode == sourceCode
                && tail.TryAddWaiter(cancellationToken, _gate, out waiterTask))
            {
                return waiterTask;
            }

            if (busState.PendingItems.Count == 0
                && busState.ActiveItem is { } active
                && active.SourceCode == sourceCode
                && active.TryAddWaiter(cancellationToken, _gate, out waiterTask))
            {
                return waiterTask;
            }

            var item = new DdcWorkItem(normalizedBus, sourceCode);
            _ = item.TryAddWaiter(cancellationToken, _gate, out waiterTask);

            if (busState.ActiveItem is null)
            {
                busState.ActiveItem = item;
                _activeOperations++;
                startPump = true;
            }
            else
            {
                busState.PendingItems.Enqueue(item);
                busState.TailPendingItem = item;
            }
        }

        if (startPump)
            _ = Task.Run(() => RunBusPumpAsync(normalizedBus, busState), CancellationToken.None);

        return waiterTask;
    }

    private async Task RunBusPumpAsync(string normalizedBus, BusQueueState busState)
    {
        try
        {
            while (true)
            {
                DdcWorkItem current;
                lock (_gate)
                {
                    current = busState.ActiveItem!;
                }

                if (current.TryBeginExecution(_gate))
                {
                    try
                    {
                        var arguments = new[]
                        {
                            "setvcp",
                            "60",
                            current.SourceCode.ToString(CultureInfo.InvariantCulture),
                            "--bus",
                            current.Bus,
                        };

                        await ExecuteDdcCommandAsync(
                                arguments,
                                _setInputTimeout,
                                current.ExecutionToken)
                            .ConfigureAwait(false);

                        current.CompleteSuccess(_gate);
                    }
                    catch (Exception ex)
                    {
                        current.CompleteFailure(ex, _gate, _shutdownToken);
                    }
                    finally
                    {
                        current.DisposeExecutionResources();
                    }
                }
                else
                {
                    current.DisposeExecutionResources();
                }

                lock (_gate)
                {
                    if (busState.PendingItems.Count == 0)
                    {
                        busState.ActiveItem = null;
                        busState.TailPendingItem = null;
                        _busQueues.Remove(normalizedBus);
                        return;
                    }

                    var next = busState.PendingItems.Dequeue();
                    if (busState.PendingItems.Count == 0)
                        busState.TailPendingItem = null;
                    busState.ActiveItem = next;
                }
            }
        }
        finally
        {
            ReleaseActiveOperation();
        }
    }

    private static async Task TerminateAndDrainAsync(
        IDdcUtilProcess process,
        Task<string> stdoutTask,
        Task<string> stderrTask)
    {
        TryKillProcessTree(process);

        try
        {
            await process.WaitForExitAsync(CancellationToken.None)
                .WaitAsync(ProcessCleanupTimeout)
                .ConfigureAwait(false);
        }
        catch
        {
            // Continue draining output streams even when exit waiting faults.
        }

        try
        {
            await Task.WhenAll(stdoutTask, stderrTask)
                .WaitAsync(ProcessCleanupTimeout)
                .ConfigureAwait(false);
        }
        catch
        {
            // Ignore stream reader exceptions caused by forced process termination.
        }
    }

    private static void TryKillProcessTree(IDdcUtilProcess process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (NotSupportedException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: false);
            }
            catch (InvalidOperationException)
            {
                // Ignore race when the process exits right before the fallback kill.
            }
        }
        catch (InvalidOperationException)
        {
            // Ignore race when the process exits right before Kill executes.
        }
    }

    private void AcquireActiveOperation()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            _activeOperations++;
        }
    }

    private void ReleaseActiveOperation()
    {
        var shouldDispose = false;
        lock (_gate)
        {
            _activeOperations--;
            if (_disposed && _activeOperations == 0 && !_primitivesDisposed)
            {
                _primitivesDisposed = true;
                shouldDispose = true;
            }
        }

        if (shouldDispose)
            DisposeSynchronizationPrimitives();
    }

    private void DisposeSynchronizationPrimitives()
    {
        _detectGate.Dispose();
        _shutdownCts.Dispose();
    }

    private void ThrowIfDisposed()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }

    private sealed class BusQueueState
    {
        public DdcWorkItem? ActiveItem;
        public readonly Queue<DdcWorkItem> PendingItems = new();
        public DdcWorkItem? TailPendingItem;
    }

    private sealed class WorkItemWaiter
    {
        public WorkItemWaiter(CancellationToken token)
        {
            Token = token;
        }

        public TaskCompletionSource Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken Token { get; }

        public CancellationTokenRegistration Registration { get; set; }

        public bool Canceled { get; set; }
    }

    private sealed class DdcWorkItem
    {
        private readonly CancellationTokenSource _executionCts = new();
        private readonly List<WorkItemWaiter> _waiters = new();
        private int _activeWaiters;
        private bool _allWaitersCanceled;
        private bool _completed;

        public DdcWorkItem(string bus, ushort sourceCode)
        {
            Bus = bus;
            SourceCode = sourceCode;
        }

        public string Bus { get; }

        public ushort SourceCode { get; }

        public CancellationToken ExecutionToken => _executionCts.Token;

        public bool TryAddWaiter(
            CancellationToken callerToken,
            object gate,
            out Task waiterTask)
        {
            if (_completed || _allWaitersCanceled)
            {
                waiterTask = Task.CompletedTask;
                return false;
            }

            if (callerToken.IsCancellationRequested)
            {
                waiterTask = Task.FromCanceled(callerToken);
                return true;
            }

            var waiter = new WorkItemWaiter(callerToken);
            _waiters.Add(waiter);
            _activeWaiters++;

            if (callerToken.CanBeCanceled)
            {
                waiter.Registration = callerToken.Register(
                    static state =>
                    {
                        var (owner, targetWaiter, syncGate) = ((DdcWorkItem, WorkItemWaiter, object))state!;
                        owner.OnWaiterCanceled(targetWaiter, syncGate);
                    },
                    (this, waiter, gate));
            }

            waiterTask = waiter.Tcs.Task;
            return true;
        }

        public bool TryBeginExecution(object gate)
        {
            WorkItemWaiter[]? canceledSnapshot = null;
            lock (gate)
            {
                if (_completed || _allWaitersCanceled || _activeWaiters == 0)
                {
                    _completed = true;
                    canceledSnapshot = _waiters.ToArray();
                }
            }

            if (canceledSnapshot is not null)
            {
                foreach (var waiter in canceledSnapshot)
                {
                    waiter.Registration.Dispose();
                    if (waiter.Canceled)
                        waiter.Tcs.TrySetCanceled(waiter.Token);
                }

                return false;
            }

            return true;
        }

        public void CompleteSuccess(object gate)
        {
            WorkItemWaiter[] snapshot;
            lock (gate)
            {
                _completed = true;
                snapshot = _waiters.ToArray();
            }

            foreach (var waiter in snapshot)
            {
                waiter.Registration.Dispose();
                if (!waiter.Canceled)
                    waiter.Tcs.TrySetResult();
            }
        }

        public void CompleteFailure(Exception exception, object gate, CancellationToken shutdownToken)
        {
            WorkItemWaiter[] snapshot;
            lock (gate)
            {
                _completed = true;
                snapshot = _waiters.ToArray();
            }

            foreach (var waiter in snapshot)
            {
                waiter.Registration.Dispose();
                if (waiter.Canceled)
                {
                    waiter.Tcs.TrySetCanceled(waiter.Token);
                }
                else if (exception is OperationCanceledException && shutdownToken.IsCancellationRequested)
                {
                    waiter.Tcs.TrySetCanceled(shutdownToken);
                }
                else if (exception is OperationCanceledException && waiter.Token.IsCancellationRequested)
                {
                    waiter.Tcs.TrySetCanceled(waiter.Token);
                }
                else
                {
                    waiter.Tcs.TrySetException(exception);
                }
            }
        }

        public void CancelForShutdown(object gate, CancellationToken shutdownToken)
        {
            WorkItemWaiter[] snapshot;
            lock (gate)
            {
                if (_completed)
                    return;

                _completed = true;
                _allWaitersCanceled = true;
                snapshot = _waiters.ToArray();
            }

            _executionCts.Cancel();

            foreach (var waiter in snapshot)
            {
                waiter.Registration.Dispose();
                waiter.Tcs.TrySetCanceled(
                    waiter.Token.IsCancellationRequested ? waiter.Token : shutdownToken);
            }
        }

        public void DisposeExecutionResources()
            => _executionCts.Dispose();

        private void OnWaiterCanceled(WorkItemWaiter waiter, object gate)
        {
            var shouldCancelExecution = false;
            lock (gate)
            {
                if (_completed || waiter.Canceled)
                    return;

                waiter.Canceled = true;
                _activeWaiters--;
                if (_activeWaiters <= 0)
                {
                    _allWaitersCanceled = true;
                    shouldCancelExecution = true;
                }
            }

            waiter.Tcs.TrySetCanceled(waiter.Token);

            if (shouldCancelExecution)
            {
                try
                {
                    _executionCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Execution already finished and disposed the token source concurrently.
                }
            }
        }
    }
}
