using PortPilot_Project.Abstractions;
using PortPilot_Project.Config;
using PortPilot_Project.Properties;
using PortPilot_Project.ViewModels;
using PortPilot.Tests.Support;
using PortPilot.Tests.TestDoubles;

namespace PortPilot.Tests;

public sealed class MonitoringTransitionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly UsbDeviceInfo Device = new(@"USB\device", "Receiver", "046D", "C534");

    [Fact]
    public async Task StartupAndTrayTogglePersistOnlyTheRunningState()
    {
        using var directory = new TemporaryDirectory();
        var store = new ConfigStore(directory.GetPath("config.json"));
        var watcher = new FakeUsbWatcher();
        watcher.ConnectedDevices.Add(Device);
        var controller = new FakeMonitorController();
        using var vm = new MainWindowViewModel(controller, watcher, store);
        await vm.InitializationTask.WaitAsync(Timeout);

        Assert.True(watcher.Running);
        Assert.Equal(Device, Assert.Single(vm.UsbTargets));
        Assert.Empty(controller.Calls);
        Assert.True((await store.LoadAsync()).MonitoringEnabled);

        vm.ToggleMonitoringActiveCommand.Execute(null);
        await vm.MonitoringTask.WaitAsync(Timeout);
        Assert.False(vm.IsMonitoringEnabled);
        Assert.False(watcher.Running);
        Assert.Equal(Resources.Msg_Status_MonitoringStopped, vm.Status);
        Assert.False((await store.LoadAsync()).MonitoringEnabled);

        vm.IsMonitoringEnabled = true;
        await vm.MonitoringTask.WaitAsync(Timeout);
        Assert.True(watcher.Running);
        Assert.Equal(2, watcher.StartCount);
        Assert.True((await store.LoadAsync()).MonitoringEnabled);
    }

    [Fact]
    public async Task DebugLogIncludesDetectedMonitorValuesOnlyWhenEnabled()
    {
        using var directory = new TemporaryDirectory();
        var store = new ConfigStore(directory.GetPath("config.json"));
        await store.SaveAsync(new AppConfig { MonitoringEnabled = false });
        var controller = new FakeMonitorController
        {
            Monitors = [new MonitorInfo("display-1", "Office")]
        };
        using var vm = new MainWindowViewModel(controller, new FakeUsbWatcher(), store);
        await vm.InitializationTask.WaitAsync(Timeout);
        Assert.Empty(vm.DebugLog);
        vm.IsDebugMode = true;
        await vm.RefreshMonitorsCommand.ExecuteAsync(null).WaitAsync(Timeout);
        Assert.Contains("First monitor: Id='display-1', Name='Office'", vm.DebugLogText);
    }

    [Fact]
    public async Task UserChangeDuringInitializationOverridesSavedSetting()
    {
        using var directory = new TemporaryDirectory();
        var store = new ConfigStore(directory.GetPath("config.json"));
        await store.SaveAsync(new AppConfig { MonitoringEnabled = true });
        var watcher = new FakeUsbWatcher();
        var controller = new FakeMonitorController(delayOperations: true);
        using var vm = new MainWindowViewModel(controller, watcher, store);
        await controller.GetMonitorsStarted.Task.WaitAsync(Timeout);
        vm.IsMonitoringEnabled = true;
        vm.IsMonitoringEnabled = false;
        controller.Release();
        await vm.InitializationTask.WaitAsync(Timeout);

        Assert.Equal(0, watcher.StartCount);
        Assert.False(vm.IsMonitoringEnabled);
        Assert.False((await store.LoadAsync()).MonitoringEnabled);
    }

    [Fact]
    public async Task FailedStartupPreservesErrorAndCanBeRetriedWithoutARecursiveStop()
    {
        using var directory = new TemporaryDirectory();
        var store = new ConfigStore(directory.GetPath("config.json"));
        var watcher = new FakeUsbWatcher
        {
            OnStart = () => throw new InvalidOperationException("Watcher startup failed.")
        };
        using var vm = new MainWindowViewModel(new FakeMonitorController(), watcher, store);
        await vm.InitializationTask.WaitAsync(Timeout);

        Assert.False(vm.IsMonitoringEnabled);
        Assert.False((await store.LoadAsync()).MonitoringEnabled);
        Assert.Contains("Watcher startup failed.", vm.Status);
        Assert.Equal(0, watcher.StopCount);
        watcher.OnStart = null;
        vm.IsMonitoringEnabled = true;
        await vm.MonitoringTask.WaitAsync(Timeout);
        Assert.True(watcher.Running);
        Assert.Equal(Resources.Msg_Status_MonitoringStarted, vm.Status);
        Assert.True((await store.LoadAsync()).MonitoringEnabled);
    }

    [Fact]
    public async Task FailedSaveDoesNotHideStartupError()
    {
        using var directory = new TemporaryDirectory();
        var store = new ConfigStore(directory.GetPath("config.json"),
            (_, _) => throw new IOException("Save failed."));
        var watcher = new FakeUsbWatcher
        {
            OnStart = () => throw new InvalidOperationException("Startup failed.")
        };
        using var vm = new MainWindowViewModel(new FakeMonitorController(), watcher, store);
        await vm.InitializationTask.WaitAsync(Timeout);

        Assert.False(vm.IsMonitoringEnabled);
        Assert.Contains("Startup failed.", vm.Status);
        Assert.Contains("Save failed.", vm.Status);
    }

    [Fact]
    public async Task TrayExitCancelsPendingScanWithoutWaitingForItsResults()
    {
        using var directory = new TemporaryDirectory();
        var store = new ConfigStore(directory.GetPath("config.json"));
        await store.SaveAsync(new AppConfig { MonitoringEnabled = false });
        var started = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyList<UsbDeviceInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new FakeUsbWatcher
        {
            ScanAsync = token =>
            {
                started.TrySetResult(token);
                return release.Task;
            }
        };
        using var vm = new MainWindowViewModel(new FakeMonitorController(), watcher, store);
        await vm.InitializationTask.WaitAsync(Timeout);
        vm.IsMonitoringEnabled = true;
        var stale = await started.Task.WaitAsync(Timeout);

        await vm.ExitApplicationCommand.ExecuteAsync(null).WaitAsync(Timeout);
        Assert.True(vm.IsExiting);
        Assert.True(stale.IsCancellationRequested);
        release.SetResult(new[] { Device });
        await vm.MonitoringTask.WaitAsync(Timeout);
        Assert.Equal(0, watcher.StartCount);
        Assert.False((await store.LoadAsync()).MonitoringEnabled);
    }

    [Fact]
    public async Task FailedStopKeepsRunningStateAndErrorUntilRetry()
    {
        using var directory = new TemporaryDirectory();
        var store = new ConfigStore(directory.GetPath("config.json"));
        var watcher = new FakeUsbWatcher();
        using var vm = new MainWindowViewModel(new FakeMonitorController(), watcher, store);
        await vm.InitializationTask.WaitAsync(Timeout);

        watcher.OnStop = () => throw new IOException("Stop failed.");
        vm.IsMonitoringEnabled = false;
        await vm.MonitoringTask.WaitAsync(Timeout);
        Assert.True(watcher.Running);
        Assert.True(vm.IsMonitoringEnabled);
        Assert.Contains("Stop failed.", vm.Status);
        Assert.True((await store.LoadAsync()).MonitoringEnabled);
        watcher.OnStop = null;
        vm.IsMonitoringEnabled = false;
        await vm.MonitoringTask.WaitAsync(Timeout);
        Assert.False(watcher.Running);
        Assert.False((await store.LoadAsync()).MonitoringEnabled);
    }

    [Fact]
    public async Task FailedScanStillAllowsLiveMonitoring()
    {
        using var directory = new TemporaryDirectory();
        var store = new ConfigStore(directory.GetPath("config.json"));
        var watcher = new FakeUsbWatcher
        {
            ScanAsync = _ => throw new TimeoutException("Scan failed.")
        };
        using var vm = new MainWindowViewModel(new FakeMonitorController(), watcher, store);
        await vm.InitializationTask.WaitAsync(Timeout);

        Assert.True(vm.IsMonitoringEnabled);
        Assert.True(watcher.Running);
        Assert.Empty(vm.UsbTargets);
        Assert.Equal(Resources.Msg_Status_MonitoringStarted, vm.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RapidRequestsDiscardStaleScanAndConvergeOnLastState(bool lastState)
    {
        using var directory = new TemporaryDirectory();
        var store = new ConfigStore(directory.GetPath("config.json"));
        var started = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new FakeUsbWatcher
        {
            ScanAsync = async token =>
            {
                if (!started.TrySetResult(token))
                    return Array.Empty<UsbDeviceInfo>();

                await release.Task.WaitAsync(Timeout, CancellationToken.None);
                return new[] { Device };
            }
        };
        using var vm = new MainWindowViewModel(new FakeMonitorController(), watcher, store);
        var stale = await started.Task.WaitAsync(Timeout);

        for (var i = 0; i < 1000; i++)
            vm.IsMonitoringEnabled = !vm.IsMonitoringEnabled;
        vm.IsMonitoringEnabled = lastState;
        Assert.True(stale.IsCancellationRequested);
        Assert.Equal(0, watcher.StartCount);
        release.SetResult();
        await vm.InitializationTask.WaitAsync(Timeout);

        Assert.Empty(vm.UsbTargets);
        Assert.Equal(lastState, vm.IsMonitoringEnabled);
        Assert.Equal(lastState, watcher.Running);
        Assert.Equal(lastState ? 1 : 0, watcher.StartCount);
        Assert.Equal(lastState, (await store.LoadAsync()).MonitoringEnabled);
    }

    [Fact]
    public async Task SupersededSaveDoesNotReplaceConfigurationWithObsoleteState()
    {
        using var directory = new TemporaryDirectory();
        var path = directory.GetPath("config.json");
        await new ConfigStore(path).SaveAsync(new AppConfig { MonitoringEnabled = false });
        using var release = new ManualResetEventSlim();
        var replacing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replaced = new List<bool>();
        var store = new ConfigStore(path, (temp, destination) =>
        {
            replaced.Add(new ConfigStore(temp).Load().MonitoringEnabled);
            File.Move(temp, destination, overwrite: true);
        }, beforeReplace: _ =>
        {
            replacing.TrySetResult();
            if (!release.Wait(Timeout))
                throw new TimeoutException();
        });

        var watcher = new FakeUsbWatcher();
        using var vm = new MainWindowViewModel(new FakeMonitorController(), watcher, store);
        await vm.InitializationTask.WaitAsync(Timeout);
        vm.IsMonitoringEnabled = true;
        await replacing.Task.WaitAsync(Timeout);
        vm.IsMonitoringEnabled = false;
        release.Set();
        await vm.MonitoringTask.WaitAsync(Timeout);

        Assert.False(watcher.Running);
        Assert.False(Assert.Single(replaced));
        Assert.False((await store.LoadAsync()).MonitoringEnabled);
    }

    [Fact]
    public async Task DisposeRacingWithTogglesCancelsScanAndPreventsLateStart()
    {
        using var directory = new TemporaryDirectory();
        var store = new ConfigStore(directory.GetPath("config.json"));
        var started = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new FakeUsbWatcher
        {
            ScanAsync = async token =>
            {
                started.TrySetResult(token);
                await release.Task.WaitAsync(Timeout, CancellationToken.None);
                return new[] { Device };
            }
        };
        using var vm = new MainWindowViewModel(new FakeMonitorController(), watcher, store);
        var stale = await started.Task.WaitAsync(Timeout);

        await Task.WhenAll(Task.Run(vm.Dispose), Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++)
                vm.IsMonitoringEnabled = i % 2 == 0;
        })).WaitAsync(Timeout);

        release.SetResult();
        await vm.InitializationTask.WaitAsync(Timeout);
        await vm.MonitoringTask.WaitAsync(Timeout);
        Assert.True(stale.IsCancellationRequested);
        Assert.Equal(0, watcher.StartCount);
        Assert.Equal(1, watcher.DisposeCount);
        Assert.Empty(vm.UsbTargets);
        Assert.False(File.Exists(store.ConfigPath));
    }
}
