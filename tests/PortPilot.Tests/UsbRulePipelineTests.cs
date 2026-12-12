using PortPilot_Project.Abstractions;
using PortPilot_Project.Config;
using PortPilot_Project.Properties;
using PortPilot_Project.ViewModels;
using PortPilot.Tests.Support;
using PortPilot.Tests.TestDoubles;

namespace PortPilot.Tests;

public sealed class UsbRulePipelineTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly UsbDeviceInfo Device = new(@"USB\A", "Receiver", "046D", "C534");

    [Fact]
    public async Task WatcherEventsApplyInOrderAndRecoverAfterFailedCommand()
    {
        using var directory = new TemporaryDirectory();
        var store = await CreateStoreAsync(directory);
        var watcher = new FakeUsbWatcher();
        var applied = Signal();
        var failed = Signal();
        var controller = new FakeMonitorController
        {
            OnSetInputAsync = (code, _) => code == 0x11
                ? Task.FromException(new IOException("DDC failed."))
                : Task.CompletedTask
        };
        using var vm = new MainWindowViewModel(controller, watcher, store);
        await vm.InitializationTask.WaitAsync(Deadline);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(vm.Status))
                return;
            if (vm.Status.Contains("DDC failed."))
                failed.TrySetResult();
            if (vm.Status == Resources.Msg_Status_RuleApplied)
                applied.TrySetResult();
        };

        watcher.Raise(UsbDeviceChangeType.Added, Device);
        watcher.Raise(UsbDeviceChangeType.Removed, Device);
        await Task.WhenAll(failed.Task, applied.Task).WaitAsync(Deadline);

        Assert.Equal(new ushort[] { 0x11, 0x12 }, controller.Calls.Select(call => call.SourceCode));
        Assert.Equal(1, controller.MaxConcurrentCalls);
    }

    [Fact]
    public async Task BacklogPreservesOneWayRulesAndDistinctDevicesSharingVidPid()
    {
        using var directory = new TemporaryDirectory();
        var store = await CreateStoreAsync(directory, includeRemoval: false);
        var watcher = new FakeUsbWatcher();
        var entered = Signal();
        var release = Signal();
        var done = Signal();
        var calls = 0;
        var controller = new FakeMonitorController
        {
            OnSetInputAsync = async (_, token) =>
            {
                if (Interlocked.Increment(ref calls) == 3)
                    done.TrySetResult();
                entered.TrySetResult();
                await release.Task.WaitAsync(Deadline, token);
            }
        };
        using var vm = new MainWindowViewModel(controller, watcher, store);
        await vm.InitializationTask.WaitAsync(Deadline);
        vm.IsDebugMode = true;
        watcher.Raise(UsbDeviceChangeType.Added, Device);
        await entered.Task.WaitAsync(Deadline);

        for (var i = 0; i < 1000; i++)
        {
            watcher.Raise(UsbDeviceChangeType.Added, Device);
            watcher.Raise(UsbDeviceChangeType.Removed, Device);
        }
        watcher.Raise(UsbDeviceChangeType.Added, Device with { DeviceId = @"USB\B" });
        Assert.Single(controller.Calls);
        release.SetResult();
        await done.Task.WaitAsync(Deadline);
        vm.IsMonitoringEnabled = false;
        await vm.MonitoringTask.WaitAsync(Deadline);

        Assert.Equal(3, controller.Calls.Count);
        Assert.All(controller.Calls, call => Assert.Equal(0x11, call.SourceCode));
        Assert.Equal(1, controller.MaxConcurrentCalls);
        Assert.Contains(vm.DebugLog, line => line.Contains("coalesced=1998, dropped=0"));
    }

    [Fact]
    public async Task FloodBoundsPendingRulesAndLogWhileKeepingTheNewestEvent()
    {
        using var directory = new TemporaryDirectory();
        var store = await CreateStoreAsync(directory);
        var watcher = new FakeUsbWatcher();
        var entered = Signal();
        var release = Signal();
        var last = Signal();
        var controller = new FakeMonitorController
        {
            OnSetInputAsync = async (code, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(Deadline, token);
                if (code == 0x12)
                    last.TrySetResult();
            }
        };
        using var vm = new MainWindowViewModel(controller, watcher, store);
        await vm.InitializationTask.WaitAsync(Deadline);
        vm.IsDebugMode = true;
        watcher.Raise(UsbDeviceChangeType.Added, Device);
        await entered.Task.WaitAsync(Deadline);

        const int burst = 10000;
        for (var i = 0; i < burst; i++)
            watcher.Raise(UsbDeviceChangeType.Added, Device with { DeviceId = $@"USB\{i}" });
        watcher.Raise(UsbDeviceChangeType.Removed, Device);
        Assert.Single(controller.Calls);
        release.SetResult();
        await last.Task.WaitAsync(Deadline);

        vm.IsMonitoringEnabled = false;
        await vm.MonitoringTask.WaitAsync(Deadline);
        Assert.Equal(1 + MainWindowViewModel.UsbEventCapacity, controller.Calls.Count);
        Assert.Equal(1, controller.MaxConcurrentCalls);
        Assert.Equal(200, vm.DebugLog.Count);
        var dropped = burst + 1 - MainWindowViewModel.UsbEventCapacity;
        Assert.Contains(vm.DebugLog, line => line.Contains($"dropped={dropped}"));
    }

    [Fact]
    public async Task StopCancelsActiveRuleAndRejectsQueuedOrDelayedEventsAfterRestart()
    {
        using var directory = new TemporaryDirectory();
        var store = await CreateStoreAsync(directory);
        var watcher = new FakeUsbWatcher();
        var entered = Signal();
        var restarted = Signal();
        var canceled = Signal();
        var controller = new FakeMonitorController
        {
            OnSetInputAsync = async (code, token) =>
            {
                if (code == 0x12)
                {
                    restarted.TrySetResult();
                    return;
                }
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    canceled.TrySetResult();
                    throw;
                }
            }
        };
        using var vm = new MainWindowViewModel(controller, watcher, store);
        await vm.InitializationTask.WaitAsync(Deadline);
        var delayedEvent = watcher.CaptureEvent(UsbDeviceChangeType.Added, Device);

        watcher.Raise(UsbDeviceChangeType.Added, Device);
        await entered.Task.WaitAsync(Deadline);
        watcher.Raise(UsbDeviceChangeType.Removed, Device);
        vm.IsMonitoringEnabled = false;
        await Task.WhenAll(vm.MonitoringTask, canceled.Task).WaitAsync(Deadline);

        Assert.Single(controller.Calls);
        Assert.Equal(Resources.Msg_Status_MonitoringStopped, vm.Status);
        vm.IsMonitoringEnabled = true;
        await vm.MonitoringTask.WaitAsync(Deadline);
        delayedEvent();
        watcher.Raise(UsbDeviceChangeType.Removed, Device);
        await restarted.Task.WaitAsync(Deadline);
        Assert.Equal(new ushort[] { 0x11, 0x12 }, controller.Calls.Select(call => call.SourceCode));
    }

    [Fact]
    public async Task FailedStopAfterSupersededStartupRestoresLiveRuleProcessing()
    {
        using var directory = new TemporaryDirectory();
        var store = await CreateStoreAsync(directory);
        var watcher = new FakeUsbWatcher();
        var started = Signal();
        using var release = new ManualResetEventSlim();
        watcher.OnStart = () =>
        {
            started.TrySetResult();
            if (!release.Wait(Deadline))
                throw new TimeoutException();
        };
        watcher.OnStop = () => throw new IOException("Still running.");
        var live = Signal();
        var controller = new FakeMonitorController
        {
            OnSetInputAsync = (_, _) =>
            {
                live.TrySetResult();
                return Task.CompletedTask;
            }
        };
        using var vm = new MainWindowViewModel(controller, watcher, store);
        await started.Task.WaitAsync(Deadline);
        vm.IsMonitoringEnabled = false;
        release.Set();
        await vm.InitializationTask.WaitAsync(Deadline);

        Assert.True(vm.IsMonitoringEnabled);
        Assert.Contains("Still running.", vm.Status);
        watcher.OnStop = null;
        watcher.Raise(UsbDeviceChangeType.Added, Device);
        await live.Task.WaitAsync(Deadline);
        Assert.Single(controller.Calls);
    }

    [Fact]
    public async Task RestartDuringSlowStopCannotAdmitOldEvents()
    {
        using var directory = new TemporaryDirectory();
        var store = await CreateStoreAsync(directory);
        var watcher = new FakeUsbWatcher();
        var stopping = Signal();
        var live = Signal();
        using var release = new ManualResetEventSlim();
        watcher.OnStop = () =>
        {
            stopping.TrySetResult();
            if (!release.Wait(Deadline))
                throw new TimeoutException();
        };
        var controller = new FakeMonitorController
        {
            OnSetInputAsync = (_, _) =>
            {
                live.TrySetResult();
                return Task.CompletedTask;
            }
        };
        using var vm = new MainWindowViewModel(controller, watcher, store);
        await vm.InitializationTask.WaitAsync(Deadline);
        var late = watcher.CaptureEvent(UsbDeviceChangeType.Added, Device);
        vm.IsMonitoringEnabled = false;
        await stopping.Task.WaitAsync(Deadline);
        vm.IsMonitoringEnabled = true;
        late();
        release.Set();
        await vm.MonitoringTask.WaitAsync(Deadline);
        watcher.Raise(UsbDeviceChangeType.Removed, Device);
        await live.Task.WaitAsync(Deadline);
        Assert.Equal(0x12, Assert.Single(controller.Calls).SourceCode);
    }

    private static TaskCompletionSource Signal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<ConfigStore> CreateStoreAsync(
        TemporaryDirectory directory, bool includeRemoval = true)
    {
        var store = new ConfigStore(directory.GetPath("config.json"));
        await store.SaveAsync(new AppConfig
        {
            Rules =
            [
                new UsbTriggerRule
                {
                    Vid = Device.Vid,
                    Pid = Device.Pid,
                    OnAdded = new UsbEventAction { MonitorId = "1", InputSource = 0x11 },
                    OnRemoved = includeRemoval
                        ? new UsbEventAction { MonitorId = "1", InputSource = 0x12 }
                        : null
                }
            ]
        });
        return store;
    }
}
