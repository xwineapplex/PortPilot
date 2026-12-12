using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using PortPilot_Project.Abstractions;

namespace PortPilot_Project.Windows;

/// <summary>
/// Watch USB device creation and deletion through a single WMI polling subscription.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WinUsbWatcher : IUsbWatcher
{
    private const string EventQuery =
        "SELECT * FROM __InstanceOperationEvent WITHIN 1 " +
        "WHERE TargetInstance ISA 'Win32_PnPEntity' AND TargetInstance.DeviceID LIKE 'USB%' " +
        "AND (__CLASS = '__InstanceCreationEvent' OR __CLASS = '__InstanceDeletionEvent')";
    private ManagementEventWatcher? _watcher;

    public event EventHandler<UsbDeviceChangedEventArgs>? DeviceChanged;

    public void Start()
    {
        if (_watcher is not null || !OperatingSystem.IsWindows())
            return;

        try
        {
            _watcher = new ManagementEventWatcher(new WqlEventQuery(EventQuery));
            _watcher.EventArrived += OnEventArrived;
            _watcher.Start();
        }
        catch (Exception)
        {
            // Stop and rethrow to let the caller handle the start failure.
            Stop();
            throw;
        }
    }

    public Task<IReadOnlyList<UsbDeviceInfo>> GetConnectedDevicesAsync(
        CancellationToken cancellationToken = default)
        => WinUsbDevices.ScanAsync(QueryConnectedDevices, cancellationToken);

    private static IEnumerable<(string DeviceId, string? Name)> QueryConnectedDevices()
    {
        if (!OperatingSystem.IsWindows())
            yield break;

        using var searcher = new ManagementObjectSearcher(
            "SELECT DeviceID, Name FROM Win32_PnPEntity WHERE DeviceID LIKE 'USB%' AND Present = TRUE");
        searcher.Options.Timeout = TimeSpan.FromSeconds(5);
        using var collection = searcher.Get();

        foreach (var device in collection)
        {
            try
            {
                yield return (device["DeviceID"]?.ToString() ?? string.Empty, device["Name"]?.ToString());
            }
            finally
            {
                // Call ManagementBaseObject.Dispose directly because it hides Component.Dispose.
                device.Dispose();
            }
        }
    }

    public void Stop()
    {
        var watcher = Interlocked.Exchange(ref _watcher, null);
        if (watcher is null)
            return;

        watcher.EventArrived -= OnEventArrived;
        try { watcher.Stop(); } catch { }
        watcher.Dispose();
    }

    public void Dispose() => Stop();

    private void OnEventArrived(object sender, EventArrivedEventArgs e)
    {
        try
        {
            var handlers = DeviceChanged;
            if (!ReferenceEquals(sender, Volatile.Read(ref _watcher)) ||
                e.NewEvent?["TargetInstance"] is not ManagementBaseObject instance)
                return;

            try
            {
                var change = WinUsbDevices.ParseChange(
                    e.NewEvent.ClassPath.ClassName,
                    instance["DeviceID"]?.ToString() ?? string.Empty,
                    instance["Name"]?.ToString());
                if (change is not null)
                    handlers?.Invoke(this, change);
            }
            finally
            {
                instance.Dispose();
            }
        }
        catch
        {
            // Swallow watcher thread exceptions to avoid crashing the background thread.
        }
    }
}
