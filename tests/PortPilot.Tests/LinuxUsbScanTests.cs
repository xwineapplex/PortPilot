using System.Diagnostics;
using PortPilot_Project.Abstractions;
using PortPilot_Project.Linux;
using PortPilot.Tests.TestDoubles;

namespace PortPilot.Tests;

public sealed class LinuxUsbScanTests
{
    private const string Export = """
        P: /devices/other
        E: SUBSYSTEM=pci
        E: ID_VENDOR_ID=1234
        E: ID_MODEL_ID=5678

        P: /devices/usb1/1-1:1.0
        E: SUBSYSTEM=usb
        E: DEVTYPE=usb_interface
        E: ID_VENDOR_ID=046d
        E: ID_MODEL_ID=c534

        P: /devices/no-model
        E: SUBSYSTEM=usb
        E: ID_VENDOR_ID=046d
        E: malformed

        P: /devices/alias
        E: SUBSYSTEM=usb
        E: DEVPATH=/devices/usb1/1-1
        E: DEVTYPE=usb_device
        E: ID_VENDOR_ID=046d
        E: ID_MODEL_ID=c534
        E: ID_VENDOR=Logitech
        E: ID_MODEL=Receiver
        E: ID_SERIAL_SHORT=ABC123
        """;

    private const string Removal = """
        UDEV remove
        ACTION=remove
        DEVPATH=/devices/usb1/1-1
        DEVTYPE=usb_device
        """;

    [Fact]
    public async Task ScanUsesDiscreteArgumentsAndSeedsPathOnlyRemoval()
    {
        var scan = new FakeUdevMonitorProcess(Export);
        ProcessStartInfo? command = null;
        using var watcher = new LinuxUsbWatcher(
            () => new FakeUdevMonitorProcess(Removal),
            isSupported: true,
            startScanProcess: info =>
            {
                command = info;
                return scan;
            });

        var device = Assert.Single(await watcher.GetConnectedDevicesAsync());
        Assert.NotNull(command);
        Assert.Equal("udevadm", command.FileName);
        Assert.Equal(new[] { "info", "--export-db" }, command.ArgumentList);
        Assert.Empty(command.Arguments);
        Assert.True(command.RedirectStandardOutput);
        Assert.True(command.RedirectStandardError);
        Assert.False(command.UseShellExecute);
        Assert.Equal(
            new UsbDeviceInfo(@"USB\VID_046D&PID_C534\ABC123", "Logitech Receiver", "046D", "C534"),
            device);
        Assert.Equal(0, scan.KillCount);
        Assert.True(scan.ReadersFinishedBeforeDisposal);
        Assert.Equal(1, scan.DisposeCount);

        var removal = Assert.Single(await ReadEventsAsync(watcher));
        Assert.Equal(UsbDeviceChangeType.Removed, removal.ChangeType);
        Assert.Equal(device, removal.Device);
    }

    [Fact]
    public async Task NonzeroExitReportsStderrAndDiscardsPartialScanResults()
    {
        var previous = new FakeUdevMonitorProcess(Export);
        var scan = new FakeUdevMonitorProcess(Export, "export failed", exitCode: 7);
        using var watcher = new LinuxUsbWatcher(
            () => new FakeUdevMonitorProcess(Removal),
            isSupported: true,
            startScanProcess: _ => previous.HasExited ? scan : previous);

        Assert.Single(await watcher.GetConnectedDevicesAsync());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => watcher.GetConnectedDevicesAsync());

        Assert.Contains("7", error.Message);
        Assert.Contains("export failed", error.Message);
        Assert.True(scan.ReadersFinishedBeforeDisposal);
        Assert.Equal(1, scan.DisposeCount);
        Assert.Empty(await ReadEventsAsync(watcher));
    }

    [Fact]
    public async Task PreCanceledScanSkipsStartupAndStartFailureAllowsRetry()
    {
        var attempts = 0;
        using var watcher = new LinuxUsbWatcher(
            () => new FakeUdevMonitorProcess(),
            isSupported: true,
            startScanProcess: _ => ++attempts == 1
                ? throw new IOException("Start failed.")
                : new FakeUdevMonitorProcess(Export));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => watcher.GetConnectedDevicesAsync(new CancellationToken(canceled: true)));
        Assert.Equal(0, attempts);
        await Assert.ThrowsAsync<IOException>(() => watcher.GetConnectedDevicesAsync());
        Assert.Single(await watcher.GetConnectedDevicesAsync());
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task TimeoutTerminatesProcessAndWaitsForBothStreams()
    {
        var scan = new FakeUdevMonitorProcess(hangUntilKilled: true);
        using var watcher = new LinuxUsbWatcher(
            () => new FakeUdevMonitorProcess(),
            isSupported: true,
            startScanProcess: _ => scan,
            scanTimeout: TimeSpan.FromMilliseconds(100));

        var task = watcher.GetConnectedDevicesAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(task.IsCompleted);
        AssertTerminated(scan);
    }

    [Fact]
    public async Task CancelingScanPropagatesCallerTokenAfterProcessCleanup()
    {
        var scan = new FakeUdevMonitorProcess(hangUntilKilled: true);
        using var watcher = new LinuxUsbWatcher(
            () => new FakeUdevMonitorProcess(), isSupported: true, startScanProcess: _ => scan);
        using var cancellation = new CancellationTokenSource();
        var task = watcher.GetConnectedDevicesAsync(cancellation.Token);
        await scan.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => task.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertTerminated(scan);
    }

    [Fact]
    public async Task StoppingDuringScanPreventsStaleRemovalAfterRestart()
    {
        var scan = new FakeUdevMonitorProcess(Export, hangUntilKilled: true);
        using var watcher = new LinuxUsbWatcher(
            () => new FakeUdevMonitorProcess(Removal), isSupported: true, startScanProcess: _ => scan);
        var task = watcher.GetConnectedDevicesAsync();
        await scan.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        watcher.Stop();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => task.WaitAsync(TimeSpan.FromSeconds(5)));

        AssertTerminated(scan);
        Assert.Empty(await ReadEventsAsync(watcher));
    }

    [Fact]
    public async Task DisposingDuringScanTerminatesChildAndRejectsFutureScans()
    {
        var scan = new FakeUdevMonitorProcess(hangUntilKilled: true);
        using var watcher = new LinuxUsbWatcher(
            () => new FakeUdevMonitorProcess(), isSupported: true, startScanProcess: _ => scan);
        var task = watcher.GetConnectedDevicesAsync();
        await scan.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        watcher.Dispose();
        AssertTerminated(scan);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => task.WaitAsync(TimeSpan.FromSeconds(5)));

        await Assert.ThrowsAsync<ObjectDisposedException>(() => watcher.GetConnectedDevicesAsync());
    }

    private static async Task<List<UsbDeviceChangedEventArgs>> ReadEventsAsync(LinuxUsbWatcher watcher)
    {
        var events = new List<UsbDeviceChangedEventArgs>();
        watcher.DeviceChanged += (_, args) => events.Add(args);
        watcher.Start();
        await watcher.ReadCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        return events;
    }

    private static void AssertTerminated(FakeUdevMonitorProcess scan)
    {
        Assert.True(scan.HasExited);
        Assert.Equal(1, scan.KillCount);
        Assert.True(scan.ReadersFinishedBeforeDisposal);
        Assert.Equal(1, scan.DisposeCount);
    }
}
