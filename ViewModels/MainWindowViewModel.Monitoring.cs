using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using PortPilot_Project.Abstractions;
using PortPilot_Project.Properties;

namespace PortPilot_Project.ViewModels;

public partial class MainWindowViewModel
{
    internal const int UsbEventCapacity = 128;
    private readonly object _monitoringGate = new();
    private readonly object _watcherGate = new();
    private bool _monitoringReady;
    private bool _changePending;
    private bool _transitionRunning;
    private bool _isMonitoringEnabled;
    private CancellationTokenSource? _transitionCts;
    private Task _monitoringTask = Task.CompletedTask;
    private volatile UsbSession? _session;

    /// <summary>
    /// Request the latest monitoring state from the main window or tray.
    /// </summary>
    public bool IsMonitoringEnabled
    {
        get => _isMonitoringEnabled;
        set
        {
            lock (_monitoringGate)
            {
                if (IsShuttingDown || !SetProperty(ref _isMonitoringEnabled, value))
                    return;

                _changePending = true;
                if (!value)
                    _session?.Queue.Complete();
                _transitionCts?.Cancel();
                if (_monitoringReady && !_transitionRunning)
                    StartTransitions();
            }
        }
    }

    /// <summary>
    /// Await all monitoring changes requested so far, including persistence.
    /// </summary>
    internal Task MonitoringTask
    {
        get { lock (_monitoringGate) return _monitoringTask; }
    }

    private Task InitializeMonitoringAsync()
    {
        lock (_monitoringGate)
        {
            if (IsShuttingDown)
                return Task.CompletedTask;

            _monitoringReady = true;
            if (_changePending)
                StartTransitions();
            else
                IsMonitoringEnabled = _config.MonitoringEnabled;

            return _monitoringTask;
        }
    }

    private void StartTransitions()
    {
        _transitionRunning = true;
        _monitoringTask = RunTransitionsAsync();
    }

    private async Task RunTransitionsAsync()
    {
        // Let the setter publish the task and collapse changes from the same UI turn.
        await Task.Yield();
        while (true)
        {
            bool enabled;
            using var transition = new CancellationTokenSource();
            var token = transition.Token;
            lock (_monitoringGate)
            {
                if (!_changePending || IsShuttingDown)
                {
                    _transitionRunning = false;
                    return;
                }

                _changePending = false;
                _transitionCts = transition;
                enabled = _isMonitoringEnabled;
            }

            try
            {
                await TransitionAsync(enabled, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Let the next request replace the superseded transition.
            }
            finally
            {
                lock (_monitoringGate)
                    _transitionCts = null;
            }
        }
    }

    private async Task TransitionAsync(bool enabled, CancellationToken token)
    {
        Exception? failure = null;
        try
        {
            if (_session is { } previous)
            {
                try
                {
                    await Task.Run(StopWatcher, token);
                }
                finally
                {
                    if (previous.Token.IsCancellationRequested)
                        await previous.Consumer;
                }

                var queue = previous.Queue;
                Log($"USB queue: coalesced={queue.CoalescedCount}, dropped={queue.DroppedCount}");
            }

            token.ThrowIfCancellationRequested();
            if (enabled)
            {
                var devices = await ScanDevicesAsync(token);
                token.ThrowIfCancellationRequested();
                await Task.Run(() => StartWatcher(token), token);
                token.ThrowIfCancellationRequested();

                _recentUsbForTargets.Clear();
                UsbTargets.Clear();
                for (var i = Math.Max(0, devices.Count - RecentUsbForTargetsLimit); i < devices.Count; i++)
                    _recentUsbForTargets.AddFirst(devices[i]);
                DiffUpdateUsbTargets(null);

                Log($"Enable scan found {devices.Count} devices");
            }
        }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            failure = ex;
        }

        lock (_monitoringGate)
        {
            token.ThrowIfCancellationRequested();
            if (IsShuttingDown)
                return;

            // Revert a failed request without scheduling another transition or losing the error.
            var session = _session;
            var running = session is not null;
            if (session is not null)
                session.Consumer = ConsumeUsbEventsAsync(session);
            _config.MonitoringEnabled = running;
            SetProperty(ref _isMonitoringEnabled, running, nameof(IsMonitoringEnabled));
            Status = failure is not null
                ? string.Format(CultureInfo.CurrentUICulture, Resources.Msg_Error_Prefix, failure.Message)
                : running ? Resources.Msg_Status_MonitoringStarted : Resources.Msg_Status_MonitoringStopped;
            Log(failure is not null ? $"USB watcher transition failed: {failure}" : $"Monitoring: {running}");
        }

        await SaveConfigAsync(
            updateStatus: false, preserveError: failure is not null, cancellationToken: token);
    }

    private async Task<IReadOnlyList<UsbDeviceInfo>> ScanDevicesAsync(CancellationToken token)
    {
        try
        {
            return await _usbWatcher.GetConnectedDevicesAsync(token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            // Keep live monitoring available when only the initial inventory failed.
            Log($"Enable scan failed: {ex}");
            return Array.Empty<UsbDeviceInfo>();
        }
    }

    private void StartWatcher(CancellationToken token)
    {
        lock (_watcherGate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(IsShuttingDown, this);
            var session = new UsbSession();
            _usbWatcher.DeviceChanged += session.Enqueue;
            try
            {
                _usbWatcher.Start();
                _session = session;
            }
            catch
            {
                _usbWatcher.DeviceChanged -= session.Enqueue;
                session.Dispose();
                throw;
            }
        }
    }

    private void StopWatcher()
    {
        lock (_watcherGate)
        {
            if (_session is null)
                return;

            EndSession();
            try
            {
                _usbWatcher.Stop();
            }
            catch
            {
                // Resume a still-running watcher with a fresh queue after a failed stop.
                var replacement = new UsbSession();
                _usbWatcher.DeviceChanged += replacement.Enqueue;
                _session = replacement;
                throw;
            }
        }
    }

    private void EndSession()
    {
        if (_session is not { } session)
            return;

        _session = null;
        _usbWatcher.DeviceChanged -= session.Enqueue;
        session.Dispose();
    }

    private async Task ConsumeUsbEventsAsync(UsbSession session)
    {
        // Resume on the UI context and allow only one rule application at a time.
        await Task.Yield();
        var token = session.Token;
        try
        {
            while (!token.IsCancellationRequested &&
                   await session.Queue.DequeueAsync(token) is { } change)
            {
                await HandleUsbDeviceChangedAsync(change, token);
                if (session.Queue.Count > 0)
                    await Task.Yield();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Finish the session without publishing a cancellation error.
        }
    }

    /// <summary>
    /// Update the USB targets and apply the matching action for a live session.
    /// </summary>
    internal async Task HandleUsbDeviceChangedAsync(
        UsbDeviceChangedEventArgs e, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || !IsMonitoringEnabled || IsShuttingDown)
            return;

        try
        {
            Log($"USB {e.ChangeType} Name='{e.Device.Name}' Vid={e.Device.Vid} Pid={e.Device.Pid}");
            Log($"USB DeviceId='{e.Device.DeviceId}'");
            DiffUpdateUsbTargets(e.Device);

            var deviceLabel = e.Device.Name ?? e.Device.DeviceId;
            Status = e.ChangeType == UsbDeviceChangeType.Added
                ? string.Format(CultureInfo.CurrentUICulture, Resources.Msg_DeviceConnected, deviceLabel)
                : string.Format(CultureInfo.CurrentUICulture, Resources.Msg_DeviceDisconnected, deviceLabel);

            await ApplyRulesAsync(e.ChangeType, e.Device, cancellationToken);
        }
        catch (Exception ex)
        {
            Log($"USB event handler failed: {ex}");
        }
    }

    private void ShutdownMonitoring()
    {
        lock (_monitoringGate)
            _transitionCts?.Cancel();

        lock (_watcherGate)
        {
            EndSession();
            try
            {
                _usbWatcher.Stop();
            }
            catch
            {
                // Continue disposal if the watcher already failed.
            }

            try
            {
                _usbWatcher.Dispose();
            }
            catch
            {
                // Allow the monitor controller to release its own resources.
            }
        }
    }

    private sealed class UsbSession : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();

        public UsbSession() => Token = _cancellation.Token;

        public CancellationToken Token { get; }
        public UsbEventQueue Queue { get; } = new(UsbEventCapacity);
        public Task Consumer { get; set; } = Task.CompletedTask;

        public void Enqueue(object? sender, UsbDeviceChangedEventArgs change)
            => Queue.TryEnqueue(change);

        public void Dispose()
        {
            Queue.Complete();
            _cancellation.Cancel();
            _cancellation.Dispose();
        }
    }
}
