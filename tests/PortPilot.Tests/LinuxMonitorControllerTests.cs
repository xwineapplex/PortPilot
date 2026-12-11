using System.Collections.Concurrent;
using PortPilot_Project.Abstractions;
using PortPilot_Project.Config;
using PortPilot_Project.Linux;
using PortPilot_Project.Properties;
using PortPilot_Project.ViewModels;
using PortPilot.Tests.Support;
using PortPilot.Tests.TestDoubles;

namespace PortPilot.Tests;

public sealed class LinuxMonitorControllerTests
{
    [Fact]
    public async Task SuccessfulProcess_ReturnsStdoutAndExitCodeZero_AndBuildsDiscreteArgumentList()
    {
        var recordedArguments = new List<IReadOnlyList<string>>();
        const string detectOutput = """
            Display 1
               I2C bus:  /dev/i2c-4
               Model:    DELL U2723QE

            Invalid display
               I2C bus:  /dev/i2c-14
               DRM connector: card0-eDP-1
            """;

        using var controller = new LinuxMonitorController(arguments =>
        {
            recordedArguments.Add(arguments.ToArray());
            return arguments[0] == "detect"
                ? new FakeDdcUtilProcess(exitCode: 0, standardOutput: detectOutput)
                : new FakeDdcUtilProcess(exitCode: 0, standardOutput: "ok");
        });

        var rawResult = await controller.ExecuteDdcCommandAsync(
            ["detect"],
            TimeSpan.FromSeconds(2),
            CancellationToken.None);
        Assert.Equal(0, rawResult.ExitCode);
        Assert.Equal(detectOutput, rawResult.StandardOutput);

        var monitors = await controller.GetMonitorsAsync();
        var monitor = Assert.Single(monitors);
        Assert.Equal("4", monitor.Id);
        Assert.Equal("DELL U2723QE", monitor.Name);

        await controller.SetInputSourceAsync("04", 0x11);

        Assert.Equal(3, recordedArguments.Count);
        Assert.Equal(["detect"], recordedArguments[1]);
        Assert.Equal(["setvcp", "60", "17", "--bus", "4"], recordedArguments[2]);
    }

    [Fact]
    public async Task NonZeroExit_ThrowsDdcCommandExceptionPreservingExitCodeAndStderr()
    {
        using var controller = new LinuxMonitorController(_ =>
            new FakeDdcUtilProcess(
                exitCode: 7,
                standardOutput: "partial stdout",
                standardError: "DDC/CI write failed on bus 2\n"));

        var exception = await Assert.ThrowsAsync<DdcCommandException>(() =>
            controller.SetInputSourceAsync("2", 0x0F));

        Assert.Equal(7, exception.ExitCode);
        Assert.Equal("partial stdout", exception.StandardOutput);
        Assert.Contains("DDC/CI write failed on bus 2", exception.StandardError);
        Assert.Contains("7", exception.Message);
        Assert.Contains("DDC/CI write failed on bus 2", exception.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("-1")]
    [InlineData("1 --sleep-multiplier 10")]
    [InlineData("/dev/i2c-1")]
    [InlineData("--bus=1")]
    [InlineData("bus1")]
    public async Task InvalidRuntimeBusAddress_ThrowsArgumentExceptionWithoutStartingProcess(string invalidBus)
    {
        var startedCount = 0;
        using var controller = new LinuxMonitorController(_ =>
        {
            Interlocked.Increment(ref startedCount);
            return new FakeDdcUtilProcess();
        });

        await Assert.ThrowsAsync<ArgumentException>(() =>
            controller.SetInputSourceAsync(invalidBus, 0x0F));

        Assert.Equal(0, startedCount);
    }

    [Fact]
    public async Task HungProcess_IsKilledOnTimeoutAndDrainsExitAndBothReaders()
    {
        FakeDdcUtilProcess? hungProcess = null;
        using var controller = new LinuxMonitorController(
            _ =>
            {
                hungProcess = new FakeDdcUtilProcess(
                    standardOutput: "partial-out",
                    standardError: "partial-err",
                    hangUntilKilled: true);
                return hungProcess;
            },
            isSupported: true,
            detectTimeout: TimeSpan.FromMilliseconds(60),
            setInputTimeout: TimeSpan.FromMilliseconds(60));

        await Assert.ThrowsAsync<TimeoutException>(() =>
            controller.SetInputSourceAsync("1", 0x0F));

        Assert.NotNull(hungProcess);
        Assert.Equal(1, hungProcess!.KillCount);
        Assert.True(hungProcess.LastKilledEntireProcessTree);
        Assert.True(hungProcess.HasExited);
        Assert.NotNull(hungProcess.StdoutReaderTask);
        Assert.NotNull(hungProcess.StderrReaderTask);
        Assert.True(hungProcess.StdoutReaderTask!.IsCompletedSuccessfully);
        Assert.True(hungProcess.StderrReaderTask!.IsCompletedSuccessfully);
        Assert.Equal(1, hungProcess.DisposeCount);
    }

    [Fact]
    public async Task HungProcess_FallsBackToSingleProcessKillWhenProcessTreeKillIsUnsupported()
    {
        FakeDdcUtilProcess? hungProcess = null;
        using var controller = new LinuxMonitorController(
            _ =>
            {
                hungProcess = new FakeDdcUtilProcess(
                    hangUntilKilled: true,
                    throwNotSupportedOnTreeKill: true);
                return hungProcess;
            },
            isSupported: true,
            setInputTimeout: TimeSpan.FromMilliseconds(60));

        await Assert.ThrowsAsync<TimeoutException>(() =>
            controller.SetInputSourceAsync("1", 0x0F));

        Assert.NotNull(hungProcess);
        Assert.Equal(2, hungProcess!.KillCount);
        Assert.False(hungProcess.LastKilledEntireProcessTree);
        Assert.True(hungProcess.HasExited);
        Assert.True(hungProcess.StdoutReaderTask!.IsCompleted);
        Assert.True(hungProcess.StderrReaderTask!.IsCompleted);
        Assert.Equal(1, hungProcess.DisposeCount);
    }

    [Fact]
    public async Task Cancellation_KillsChildAndLeavesNoProcessOrReaderTaskRunning()
    {
        var fakeProcess = new FakeDdcUtilProcess(hangUntilKilled: true);
        using var controller = new LinuxMonitorController(_ => fakeProcess);
        using var cts = new CancellationTokenSource();

        var commandTask = controller.SetInputSourceAsync("3", 0x11, cts.Token);
        await fakeProcess.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => commandTask.WaitAsync(TimeSpan.FromSeconds(2)));

        // Wait for cleanup separately because the caller can observe cancellation before disposal.
        var readersAtDispose = await fakeProcess.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, fakeProcess.KillCount);
        Assert.True(fakeProcess.LastKilledEntireProcessTree);
        Assert.True(fakeProcess.HasExited);
        Assert.NotNull(fakeProcess.StdoutReaderTask);
        Assert.NotNull(fakeProcess.StderrReaderTask);
        Assert.True(readersAtDispose.StdoutCompleted);
        Assert.True(readersAtDispose.StderrCompleted);
        Assert.Equal(1, fakeProcess.DisposeCount);
    }

    [Fact]
    public async Task CancelingOneCoalescedRequest_LeavesSharedCommandRunningForOtherCaller()
    {
        var process = new FakeDdcUtilProcess(deferExit: true);
        using var controller = new LinuxMonitorController(_ => process);
        using var cts = new CancellationTokenSource();

        var first = controller.SetInputSourceAsync("3", 0x11, cts.Token);
        await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = controller.SetInputSourceAsync("3", 0x11);

        cts.Cancel();

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => first.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(cts.Token, canceled.CancellationToken);
        Assert.False(second.IsCompleted);
        Assert.False(process.HasExited);

        process.Complete();
        await second.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, process.KillCount);
        Assert.Equal(1, process.DisposeCount);
    }

    [Fact]
    public async Task TwoCommandsForOneMonitor_NeverExecuteConcurrentlyAndRunInQueuedOrder()
    {
        var activeOnBus = 0;
        var maxConcurrentOnBus = 0;
        var startedSources = new List<string>();
        var processes = new ConcurrentQueue<FakeDdcUtilProcess>();
        var firstProcessStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondProcessStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var controller = new LinuxMonitorController(arguments =>
        {
            var current = Interlocked.Increment(ref activeOnBus);
            UpdateMax(ref maxConcurrentOnBus, current);

            lock (startedSources)
            {
                startedSources.Add(arguments[2]);
            }

            var proc = new FakeDdcUtilProcess(deferExit: true);
            processes.Enqueue(proc);

            var count = startedSources.Count;
            if (count == 1)
                firstProcessStarted.TrySetResult();
            else if (count == 2)
                secondProcessStarted.TrySetResult();

            return proc;
        });

        var firstTask = controller.SetInputSourceAsync("1", 0x0F);
        await firstProcessStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Use "01" to verify canonical bus normalization maps to the same bus "1" queue.
        var secondTask = controller.SetInputSourceAsync("01", 0x11);
        await Task.Delay(40);
        Assert.False(secondProcessStarted.Task.IsCompleted);

        Assert.True(processes.TryDequeue(out var firstProc));
        Interlocked.Decrement(ref activeOnBus);
        firstProc!.Complete(exitCode: 0);
        await firstTask.WaitAsync(TimeSpan.FromSeconds(2));

        await secondProcessStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(processes.TryDequeue(out var secondProc));
        Interlocked.Decrement(ref activeOnBus);
        secondProc!.Complete(exitCode: 0);
        await secondTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, maxConcurrentOnBus);
        Assert.Equal(["15", "17"], startedSources);
    }

    [Fact]
    public async Task RedundantRequestsTargetingSameMonitorAndInputSource_AreCoalesced()
    {
        var launchedCommands = new List<(string Bus, string Source)>();
        var firstProcess = new FakeDdcUtilProcess(deferExit: true);
        var secondProcess = new FakeDdcUtilProcess(deferExit: true);
        var callIndex = 0;

        using var controller = new LinuxMonitorController(arguments =>
        {
            lock (launchedCommands)
            {
                launchedCommands.Add((arguments[4], arguments[2]));
            }

            return Interlocked.Increment(ref callIndex) == 1 ? firstProcess : secondProcess;
        });

        // Start 0x0F on bus 1 and send two duplicate in-flight 0x0F requests.
        var active1 = controller.SetInputSourceAsync("1", 0x0F);
        await firstProcess.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var activeDuplicate2 = controller.SetInputSourceAsync("1", 0x0F);
        var activeDuplicate3 = controller.SetInputSourceAsync("1", 0x0F);

        // Also burst five redundant queued requests for 0x11 behind 0x0F.
        var queuedBatch = Enumerable.Range(0, 5)
            .Select(_ => controller.SetInputSourceAsync("1", 0x11))
            .ToArray();

        firstProcess.Complete(exitCode: 0);
        await Task.WhenAll(active1, activeDuplicate2, activeDuplicate3).WaitAsync(TimeSpan.FromSeconds(2));

        await secondProcess.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        secondProcess.Complete(exitCode: 0);
        await Task.WhenAll(queuedBatch).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(2, launchedCommands.Count);
        Assert.Equal(("1", "15"), launchedCommands[0]);
        Assert.Equal(("1", "17"), launchedCommands[1]);
    }

    [Fact]
    public async Task CommandsForDifferentMonitors_ExecuteConcurrentlyPerDocumentedPolicy()
    {
        var bus1Process = new FakeDdcUtilProcess(deferExit: true);
        var bus2Process = new FakeDdcUtilProcess(deferExit: true);

        using var controller = new LinuxMonitorController(arguments =>
            arguments[4] == "1" ? bus1Process : bus2Process);

        var bus1Task = controller.SetInputSourceAsync("1", 0x0F);
        var bus2Task = controller.SetInputSourceAsync("2", 0x11);

        // Both buses start concurrently without bus 1 completing first.
        await Task.WhenAll(bus1Process.Started.Task, bus2Process.Started.Task)
            .WaitAsync(TimeSpan.FromSeconds(2));

        bus2Process.Complete(exitCode: 0);
        await bus2Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(bus1Task.IsCompleted);

        bus1Process.Complete(exitCode: 0);
        await bus1Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Dispose_CancelsActiveAndQueuedWorkAndDisposesSynchronizationPrimitives()
    {
        var activeProcess = new FakeDdcUtilProcess(hangUntilKilled: true);
        var controller = new LinuxMonitorController(_ => activeProcess);

        var activeTask = controller.SetInputSourceAsync("1", 0x0F);
        await activeProcess.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var queuedTask = controller.SetInputSourceAsync("1", 0x11);

        controller.Dispose();
        controller.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeTask);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedTask);

        // Wait briefly for the pump's finally block to release the last active operation.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!controller.ArePrimitivesDisposed && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.True(controller.IsDisposed);
        Assert.True(controller.ArePrimitivesDisposed);
        Assert.Equal(1, activeProcess.KillCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => controller.SetInputSourceAsync("1", 0x0F));
    }

    [Fact]
    public async Task MainWindowViewModel_NeverReportsSuccessStatusAfterFailedDdcCommand()
    {
        using var directory = new TemporaryDirectory();
        var configStore = new ConfigStore(directory.GetPath("config.json"));
        await configStore.SaveAsync(new AppConfig
        {
            MonitoringEnabled = true,
            Rules =
            [
                new UsbTriggerRule
                {
                    Vid = "046D",
                    Pid = "C52B",
                    OnAdded = new UsbEventAction { MonitorId = "1", InputSource = 0x11 },
                },
            ],
        });

        const string detectOutput = """
            Display 1
               I2C bus:  /dev/i2c-1
               Model:    DELL U2412M
            """;

        using var linuxController = new LinuxMonitorController(arguments =>
            arguments[0] == "detect"
                ? new FakeDdcUtilProcess(exitCode: 0, standardOutput: detectOutput)
                : new FakeDdcUtilProcess(exitCode: 1, standardError: "DDC bus 1 NACK"));

        var watcher = new FakeUsbWatcher();
        using var vm = new MainWindowViewModel(linuxController, watcher, configStore);
        await vm.InitializationTask.WaitAsync(TimeSpan.FromSeconds(2));

        var hdmiOption = vm.InputSourceOptions.First(o => o.Code == 0x11);
        await vm.TestInputSourceCommand.ExecuteAsync(hdmiOption);

        Assert.NotEqual(Resources.Msg_Status_CommandSent, vm.Status);
        Assert.Contains("DDC bus 1 NACK", vm.Status);

        await vm.HandleUsbDeviceChangedAsync(new UsbDeviceChangedEventArgs(
            UsbDeviceChangeType.Added,
            new UsbDeviceInfo("usb-1", "Receiver", "046D", "C52B")));

        Assert.NotEqual(Resources.Msg_Status_RuleApplied, vm.Status);
        Assert.Contains("DDC bus 1 NACK", vm.Status);
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        var current = Volatile.Read(ref target);
        while (candidate > current)
        {
            var observed = Interlocked.CompareExchange(ref target, candidate, current);
            if (observed == current)
                return;
            current = observed;
        }
    }
}
