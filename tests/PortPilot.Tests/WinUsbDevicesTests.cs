using PortPilot_Project.Abstractions;
using PortPilot_Project.Windows;

namespace PortPilot.Tests;

public sealed class WinUsbDevicesTests
{
    private const string DeviceId = @"USB\VID_046d&PID_c534\ABC123";

    [Fact]
    public async Task ScanRunsOffTheCallingThreadAndFiltersDevicesWithoutVidOrPid()
    {
        var workerThread = 0;
        IEnumerable<(string, string?)> Query()
        {
            workerThread = Environment.CurrentManagedThreadId;
            yield return (@"USB\ROOT_HUB", null);
            yield return (@"USB\VID_1234", null);
            yield return (DeviceId, "Receiver");
        }

        var (callerThread, scan) = await Task.Factory.StartNew(
            () => (Environment.CurrentManagedThreadId, WinUsbDevices.ScanAsync(Query, CancellationToken.None)),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var device = Assert.Single(await scan);
        Assert.NotEqual(callerThread, workerThread);
        Assert.Equal(new UsbDeviceInfo(DeviceId, "Receiver", "046D", "C534"), device);
    }

    [Fact]
    public async Task PreCanceledScanDoesNotIssueQuery()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WinUsbDevices.ScanAsync(() => throw new InvalidOperationException("Unexpected query."),
                new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task CancellationDuringEnumerationReleasesRowsAndDiscardsPartialResults()
    {
        using var cancellation = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = false;
        IEnumerable<(string, string?)> Query()
        {
            try
            {
                yield return (DeviceId, "Receiver");
                waiting.SetResult();
                if (!cancellation.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException();
                yield return (DeviceId, null);
                throw new InvalidOperationException("Unexpected extra row.");
            }
            finally
            {
                released = true;
            }
        }

        var scan = WinUsbDevices.ScanAsync(Query, cancellation.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.True(released);
    }

    [Fact]
    public async Task QueryFailurePropagatesInsteadOfReturningAPartialSnapshot()
    {
        IEnumerable<(string, string?)> Query()
        {
            yield return (DeviceId, null);
            throw new UnauthorizedAccessException("Simulated WMI failure.");
        }

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => WinUsbDevices.ScanAsync(Query, CancellationToken.None));
    }

    [Theory]
    [InlineData("__InstanceCreationEvent", UsbDeviceChangeType.Added)]
    [InlineData("__InstanceDeletionEvent", UsbDeviceChangeType.Removed)]
    public void CombinedSubscriptionPreservesDeviceIdentityAndChangeType(
        string eventClass, UsbDeviceChangeType expected)
    {
        var change = WinUsbDevices.ParseChange(eventClass, DeviceId, null);

        Assert.NotNull(change);
        Assert.Equal(expected, change.ChangeType);
        Assert.Equal(new UsbDeviceInfo(DeviceId, null, "046D", "C534"), change.Device);
    }

    [Fact]
    public void CombinedSubscriptionIgnoresModificationsAndDevicesWithoutIds()
    {
        Assert.Null(WinUsbDevices.ParseChange("__InstanceModificationEvent", DeviceId, "Receiver"));
        Assert.Null(WinUsbDevices.ParseChange("__InstanceCreationEvent", @"USB\ROOT_HUB", null));
    }
}
