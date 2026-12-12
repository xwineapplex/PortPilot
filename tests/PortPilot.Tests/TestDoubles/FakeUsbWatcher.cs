using PortPilot_Project.Abstractions;

namespace PortPilot.Tests.TestDoubles;

internal sealed class FakeUsbWatcher : IUsbWatcher
{
    public event EventHandler<UsbDeviceChangedEventArgs>? DeviceChanged;

    public int StartCount { get; private set; }

    public int StopCount { get; private set; }

    public int DisposeCount { get; private set; }

    public List<UsbDeviceInfo> ConnectedDevices { get; } = new();

    internal Func<CancellationToken, Task<IReadOnlyList<UsbDeviceInfo>>>? ScanAsync { get; init; }
    internal Action? OnStart { get; set; }
    internal Action? OnStop { get; set; }
    internal bool Running { get; private set; }

    public void Start()
    {
        StartCount++;
        OnStart?.Invoke();
        Running = true;
    }

    public void Stop()
    {
        StopCount++;
        OnStop?.Invoke();
        Running = false;
    }

    public Task<IReadOnlyList<UsbDeviceInfo>> GetConnectedDevicesAsync(
        CancellationToken cancellationToken = default)
        => ScanAsync?.Invoke(cancellationToken)
           ?? Task.FromResult<IReadOnlyList<UsbDeviceInfo>>(ConnectedDevices.ToList());

    internal Action CaptureEvent(UsbDeviceChangeType changeType, UsbDeviceInfo device)
    {
        var handlers = DeviceChanged;
        return () => handlers?.Invoke(this, new UsbDeviceChangedEventArgs(changeType, device));
    }

    public void Raise(UsbDeviceChangeType changeType, UsbDeviceInfo device)
        => DeviceChanged?.Invoke(this, new UsbDeviceChangedEventArgs(changeType, device));

    public void Dispose()
        => DisposeCount++;
}
