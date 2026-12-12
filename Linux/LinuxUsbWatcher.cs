using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PortPilot_Project.Abstractions;
using PortPilot_Project.Properties;

namespace PortPilot_Project.Linux;

public sealed class LinuxUsbWatcher : IUsbWatcher
{
    private readonly object _lifecycleGate = new();
    private readonly Func<IUdevMonitorProcess> _startProcess;
    private readonly Func<ProcessStartInfo, IUdevMonitorProcess> _startScanProcess;
    private readonly TimeSpan _scanTimeout;
    private readonly bool _isSupported;
    private IUdevMonitorProcess? _process;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _scanCts;
    private Task? _scanTask;
    private Task? _readTask;
    private Task? _stderrTask;
    private Dictionary<string, UsbDeviceInfo> _knownDevices = new();
    private bool _disposed;

    public LinuxUsbWatcher()
        : this(UdevMonitorProcess.Start, OperatingSystem.IsLinux())
    {
    }

    internal LinuxUsbWatcher(
        Func<IUdevMonitorProcess> startProcess,
        bool isSupported,
        Func<ProcessStartInfo, IUdevMonitorProcess>? startScanProcess = null,
        TimeSpan? scanTimeout = null)
    {
        _startProcess = startProcess;
        _isSupported = isSupported;
        _startScanProcess = startScanProcess ?? UdevMonitorProcess.Start;
        _scanTimeout = scanTimeout ?? TimeSpan.FromSeconds(10);
        if (_scanTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(scanTimeout));
    }

    internal Task ReadCompletion => _readTask ?? Task.CompletedTask;

    public event EventHandler<UsbDeviceChangedEventArgs>? DeviceChanged;

    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _process is not null || !_isSupported)
                return;

            var cts = new CancellationTokenSource();
            IUdevMonitorProcess? process = null;
            try
            {
                process = _startProcess();
                var token = cts.Token;
                var readTask = Task.Run(() => ReadLoopAsync(process.StandardOutput, token), token);
                var stderrTask = Task.Run(() => DrainStandardErrorAsync(process.StandardError, token), token);

                _process = process;
                _cts = cts;
                _readTask = readTask;
                _stderrTask = stderrTask;
            }
            catch
            {
                cts.Cancel();
                cts.Dispose();
                process?.Dispose();
                throw;
            }
        }
    }

    private async Task ReadLoopAsync(TextReader output, CancellationToken token)
    {
        var parser = new LinuxUsbEventParser();

        try
        {
            while (await output.ReadLineAsync(token) is { } line)
            {
                token.ThrowIfCancellationRequested();
                ProcessParsedEvent(parser.ReadLine(line), token);
            }

            if (!token.IsCancellationRequested)
                ProcessParsedEvent(parser.Complete(), token);
        }
        catch (OperationCanceledException)
        {
            // Treat cancellation as the expected watcher shutdown path.
        }
        catch (ObjectDisposedException) when (token.IsCancellationRequested)
        {
            // Treat stream disposal during shutdown as expected.
        }
        catch (Exception ex)
        {
            Console.WriteLine(string.Format(
                CultureInfo.CurrentUICulture,
                Resources.Msg_Error_LinuxUsbWatcher,
                ex.Message));
        }
    }

    private static async Task DrainStandardErrorAsync(TextReader standardError, CancellationToken token)
    {
        try
        {
            while (await standardError.ReadLineAsync(token) is not null)
                token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            // Treat cancellation as the expected watcher shutdown path.
        }
        catch (ObjectDisposedException) when (token.IsCancellationRequested)
        {
            // Treat stream disposal during shutdown as expected.
        }
        catch (Exception ex)
        {
            Console.WriteLine(string.Format(
                CultureInfo.CurrentUICulture,
                Resources.Msg_Error_LinuxUsbWatcher,
                ex.Message));
        }
    }

    private void ProcessParsedEvent(
        IReadOnlyDictionary<string, string>? properties,
        CancellationToken token)
    {
        var handlers = DeviceChanged;
        if (properties is null) return;
        if (!properties.TryGetValue("ACTION", out var action)) return;
        if (!properties.TryGetValue("DEVPATH", out var devPath)) return;

        // Filter by DEVTYPE to avoid interface duplicates.
        // Proceed when DEVTYPE is missing to avoid missing events.
        if (properties.TryGetValue("DEVTYPE", out var devType) && devType != "usb_device")
            return;

        if (action == "add")
        {
            if (!properties.TryGetValue("ID_VENDOR_ID", out var vid)) return;
            if (!properties.TryGetValue("ID_MODEL_ID", out var pid)) return;

            var info = CreateDevice(properties, devPath, vid, pid);
            lock (_lifecycleGate)
            {
                token.ThrowIfCancellationRequested();
                _knownDevices[devPath] = info;
            }
            handlers?.Invoke(this, new UsbDeviceChangedEventArgs(UsbDeviceChangeType.Added, info));
        }
        else if (action == "remove")
        {
            UsbDeviceInfo? info = null;
            string? keyToRemove = null;

            lock (_lifecycleGate)
            {
                token.ThrowIfCancellationRequested();
                if (_knownDevices.TryGetValue(devPath, out var found))
                {
                    info = found;
                    keyToRemove = devPath;
                }
                else
                {
                    // Fall back to VID/PID matching when properties are available.
                    // Handle cases where the initial scan used a different path.
                    if (properties.TryGetValue("ID_VENDOR_ID", out var vid) &&
                        properties.TryGetValue("ID_MODEL_ID", out var pid))
                    {
                        var serial = properties.TryGetValue("ID_SERIAL_SHORT", out var s) ? s : null;
                        var vidUpper = vid.ToUpperInvariant();
                        var pidUpper = pid.ToUpperInvariant();

                        // Find matching device in known devices.
                        foreach (var kvp in _knownDevices)
                        {
                            if (kvp.Value.Vid == vidUpper && kvp.Value.Pid == pidUpper)
                            {
                                // Match by serial when available.
                                // Check serial in the known DeviceId when present.
                                if (serial != null && kvp.Value.DeviceId.Contains(serial))
                                {
                                    info = kvp.Value;
                                    keyToRemove = kvp.Key;
                                    break;
                                }
                                // When serial is unavailable, keep the first VID/PID match.
                                if (info == null)
                                {
                                    info = kvp.Value;
                                    keyToRemove = kvp.Key;
                                }
                            }
                        }

                        info ??= CreateDevice(properties, devPath, vid, pid);
                    }
                }

                if (keyToRemove != null)
                {
                    _knownDevices.Remove(keyToRemove);
                }
            }

            if (info != null)
            {
                handlers?.Invoke(this, new UsbDeviceChangedEventArgs(UsbDeviceChangeType.Removed, info));
            }
        }
    }

    private static UsbDeviceInfo CreateDevice(
        IReadOnlyDictionary<string, string> properties,
        string path,
        string vid,
        string pid)
    {
        var name = properties.GetValueOrDefault("ID_MODEL", Resources.Common_Unknown);
        if (properties.TryGetValue("ID_VENDOR", out var vendor) && vendor.Length > 0)
            name = $"{vendor} {name}";

        var serial = properties.GetValueOrDefault("ID_SERIAL_SHORT", path);
        vid = vid.ToUpperInvariant();
        pid = pid.ToUpperInvariant();
        return new UsbDeviceInfo($"USB\\VID_{vid}&PID_{pid}\\{serial}", name, vid, pid);
    }

    /// <summary>
    /// Enumerate connected USB devices without blocking the dispatcher.
    /// </summary>
    /// <param name="cancellationToken">Observe cancellation during startup and scanning.</param>
    /// <returns>Return the devices from the completed scan.</returns>
    public async Task<IReadOnlyList<UsbDeviceInfo>> GetConnectedDevicesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isSupported)
            return Array.Empty<UsbDeviceInfo>();

        using var scan = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = scan.Token;
        Task<Dictionary<string, UsbDeviceInfo>> scanTask;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _scanCts?.Cancel();
            // Discard any previous snapshot if a new startup scan fails before replacement.
            if (_process is null)
                _knownDevices.Clear();
            _scanCts = scan;
            scanTask = Task.Run(() => ScanAsync(token), token);
            _scanTask = scanTask;
        }

        try
        {
            var devices = await scanTask.ConfigureAwait(false);
            var snapshot = devices.Values.ToArray();
            lock (_lifecycleGate)
            {
                token.ThrowIfCancellationRequested();
                // Seed removal matching only before live events take ownership of the cache.
                if (_process is null && !_disposed)
                    _knownDevices = devices;
            }
            return snapshot;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            lock (_lifecycleGate)
            {
                if (_scanCts == scan)
                {
                    _scanCts = null;
                    _scanTask = null;
                }
            }
        }
    }

    private async Task<Dictionary<string, UsbDeviceInfo>> ScanAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_scanTimeout);
        var token = timeout.Token;
        token.ThrowIfCancellationRequested();

        using var process = _startScanProcess(UdevMonitorProcess.CreateStartInfo("info", "--export-db"));
        try
        {
            return await ReadScanAsync(process, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"udevadm info --export-db exceeded {_scanTimeout}.");
        }
    }

    private static async Task<Dictionary<string, UsbDeviceInfo>> ReadScanAsync(
        IUdevMonitorProcess process,
        CancellationToken token)
    {
        var devices = ParseScanAsync(process, token);
        var stderr = ReadScanErrorAsync(process, token);
        var completion = Task.WhenAll(devices, stderr, process.WaitForExitAsync());
        try
        {
            await completion.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            TryTerminate(process);
            try
            {
                await completion.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Preserve the original failure after a bounded wait for exit and both readers.
            }

            throw;
        }

        if (process.ExitCode != 0)
        {
            var detail = (await stderr.ConfigureAwait(false)).Trim();
            throw new InvalidOperationException(string.Format(
                CultureInfo.CurrentUICulture,
                Resources.Msg_Error_UdevadmScanFailed,
                $"{process.ExitCode} ({detail})"));
        }

        return await devices.ConfigureAwait(false);
    }

    private static async Task<string> ReadScanErrorAsync(
        IUdevMonitorProcess process,
        CancellationToken token)
    {
        using var reader = process.StandardError;
        return await reader.ReadToEndAsync(token).ConfigureAwait(false);
    }

    private static async Task<Dictionary<string, UsbDeviceInfo>> ParseScanAsync(
        IUdevMonitorProcess process,
        CancellationToken token)
    {
        using var reader = process.StandardOutput;
        var devices = new Dictionary<string, UsbDeviceInfo>(StringComparer.Ordinal);
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        string? path = null;

        void FlushDevice()
        {
            if (path is not null &&
                properties.GetValueOrDefault("SUBSYSTEM") == "usb" &&
                properties.GetValueOrDefault("DEVTYPE", "usb_device") == "usb_device" &&
                properties.TryGetValue("ID_VENDOR_ID", out var vid) &&
                properties.TryGetValue("ID_MODEL_ID", out var pid))
            {
                var devPath = properties.GetValueOrDefault("DEVPATH", path);
                devices[devPath] = CreateDevice(properties, devPath, vid, pid);
            }
            properties.Clear();
            path = null;
        }

        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (line.Length == 0)
            {
                FlushDevice();
            }
            else if (line.StartsWith("P: ", StringComparison.Ordinal))
            {
                FlushDevice();
                path = line[3..].Trim();
            }
            else if (line.StartsWith("E: ", StringComparison.Ordinal))
            {
                var separator = line.IndexOf('=', 3);
                if (separator > 3)
                    properties[line[3..separator]] = line[(separator + 1)..];
            }
        }
        FlushDevice();
        return devices;
    }

    private static void TryTerminate(IUdevMonitorProcess process)
    {
        try
        {
            if (process.HasExited)
                return;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (NotSupportedException)
            {
                process.Kill(entireProcessTree: false);
            }
        }
        catch
        {
            // Continue cleanup if the process exits during termination.
        }
    }

    public void Stop()
    {
        IUdevMonitorProcess? process;
        CancellationTokenSource? cts;
        Task? scanTask;
        Task? readTask;
        Task? stderrTask;

        lock (_lifecycleGate)
        {
            _scanCts?.Cancel();
            scanTask = _scanTask;
            process = _process;
            cts = _cts;
            readTask = _readTask;
            stderrTask = _stderrTask;

            _process = null;
            _cts = null;
            _readTask = null;
            _stderrTask = null;
            cts?.Cancel();
            _knownDevices.Clear();
        }

        if (process is not null)
        {
            TryTerminate(process);
            try { process.WaitForExit(TimeSpan.FromSeconds(2)); } catch { }
        }

        var tasks = new[] { scanTask, readTask, stderrTask }.OfType<Task>().ToArray();
        if (tasks.Length > 0)
        {
            try { Task.WaitAll(tasks, TimeSpan.FromSeconds(2)); } catch { }
        }

        process?.Dispose();
        cts?.Dispose();
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;

            _disposed = true;
        }

        Stop();
    }
}
