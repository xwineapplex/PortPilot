using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PortPilot_Project.Abstractions;

public interface IUsbWatcher : IDisposable
{
    event EventHandler<UsbDeviceChangedEventArgs>? DeviceChanged;
    void Start();
    void Stop();

    /// <summary>
    /// Scan connected USB devices without blocking the UI thread.
    /// </summary>
    /// <param name="cancellationToken">Cancel the scan on a new request or shutdown.</param>
    /// <returns>Return a snapshot of the connected devices.</returns>
    Task<IReadOnlyList<UsbDeviceInfo>> GetConnectedDevicesAsync(
        CancellationToken cancellationToken = default);
}
