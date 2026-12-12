using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PortPilot_Project.Abstractions;

namespace PortPilot_Project.Windows;

/// <summary>
/// Apply the same USB identity filters to Windows device snapshots and notifications.
/// </summary>
internal static partial class WinUsbDevices
{
    [GeneratedRegex(@"VID_([0-9A-Fa-f]{4})")]
    private static partial Regex VidRegex();

    [GeneratedRegex(@"PID_([0-9A-Fa-f]{4})")]
    private static partial Regex PidRegex();

    /// <summary>
    /// Run the synchronous query and enumerate its rows on a worker thread.
    /// </summary>
    /// <param name="query">Provide the device identifier and name for each WMI row.</param>
    /// <param name="cancellationToken">Cancel a superseded scan between WMI calls.</param>
    /// <returns>Return the matching devices after a complete scan.</returns>
    internal static Task<IReadOnlyList<UsbDeviceInfo>> ScanAsync(
        Func<IEnumerable<(string DeviceId, string? Name)>> query,
        CancellationToken cancellationToken)
        => Task.Run<IReadOnlyList<UsbDeviceInfo>>(() =>
        {
            var devices = new List<UsbDeviceInfo>();
            foreach (var (deviceId, name) in query())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ParseDevice(deviceId, name) is { } device)
                    devices.Add(device);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return devices;
        }, cancellationToken);

    /// <summary>
    /// Translate Windows creation and deletion notifications into USB changes.
    /// </summary>
    /// <param name="eventClass">Provide the WMI notification class.</param>
    /// <param name="deviceId">Provide the Windows device identifier.</param>
    /// <param name="name">Provide the optional device name.</param>
    /// <returns>Return a USB change or null for unrelated notifications.</returns>
    internal static UsbDeviceChangedEventArgs? ParseChange(
        string eventClass, string deviceId, string? name)
    {
        UsbDeviceChangeType changeType;
        if (eventClass.Equals("__InstanceCreationEvent", StringComparison.OrdinalIgnoreCase))
            changeType = UsbDeviceChangeType.Added;
        else if (eventClass.Equals("__InstanceDeletionEvent", StringComparison.OrdinalIgnoreCase))
            changeType = UsbDeviceChangeType.Removed;
        else
            return null;

        return ParseDevice(deviceId, name) is { } device
            ? new UsbDeviceChangedEventArgs(changeType, device)
            : null;
    }

    private static UsbDeviceInfo? ParseDevice(string deviceId, string? name)
    {
        var vid = VidRegex().Match(deviceId);
        var pid = PidRegex().Match(deviceId);
        return vid.Success && pid.Success
            ? new UsbDeviceInfo(deviceId, name,
                vid.Groups[1].Value.ToUpperInvariant(), pid.Groups[1].Value.ToUpperInvariant())
            : null;
    }
}
