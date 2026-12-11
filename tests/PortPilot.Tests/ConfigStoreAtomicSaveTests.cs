using System.Text.Json;
using PortPilot_Project.Config;
using PortPilot.Tests.Support;

namespace PortPilot.Tests;

public sealed class ConfigStoreAtomicSaveTests
{
    [Fact]
    public async Task SaveAsync_ProducesValidJsonLoadableImmediatelySyncAndAsync()
    {
        using var directory = new TemporaryDirectory();
        var configPath = directory.GetPath("config.json");
        var store = new ConfigStore(configPath);
        var expected = new AppConfig
        {
            Language = "zh-Hant",
            LastSelectedMonitorId = "mon-1",
            LastInputSource = 0x11,
            MinimizeToTrayOnClose = false,
            MonitoringEnabled = false,
            Rules =
            [
                new UsbTriggerRule
                {
                    Vid = "046D",
                    Pid = "C52B",
                    OnAdded = new UsbEventAction { MonitorId = "mon-1", InputSource = 0x0F },
                    OnRemoved = new UsbEventAction { MonitorId = "mon-1", InputSource = 0x11 },
                },
            ],
        };

        await store.SaveAsync(expected);

        var rawJson = await File.ReadAllTextAsync(configPath);
        using var jsonDoc = JsonDocument.Parse(rawJson);
        Assert.Equal("zh-Hant", jsonDoc.RootElement.GetProperty("language").GetString());

        var loadedAsync = await store.LoadAsync();
        var loadedSync = store.Load();

        Assert.Equal("zh-Hant", loadedAsync.Language);
        Assert.Equal("mon-1", loadedAsync.LastSelectedMonitorId);
        Assert.Equal((ushort)0x11, loadedAsync.LastInputSource);
        Assert.False(loadedAsync.MinimizeToTrayOnClose);
        Assert.False(loadedAsync.MonitoringEnabled);
        var rule = Assert.Single(loadedAsync.Rules);
        Assert.Equal("046D", rule.Vid);
        Assert.Equal("C52B", rule.Pid);
        Assert.Equal((ushort)0x0F, rule.OnAdded?.InputSource);
        Assert.Equal((ushort)0x11, rule.OnRemoved?.InputSource);

        Assert.Equal("zh-Hant", loadedSync.Language);
        Assert.Single(loadedSync.Rules);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
    }

    [Fact]
    public async Task SaveAsync_WhenPreCanceled_LeavesPreviousFileByteForByteUnchanged()
    {
        using var directory = new TemporaryDirectory();
        var configPath = directory.GetPath("config.json");
        var store = new ConfigStore(configPath);
        await store.SaveAsync(new AppConfig { Language = "en-US", MonitoringEnabled = true });
        var expectedBytes = await File.ReadAllBytesAsync(configPath);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.SaveAsync(new AppConfig { Language = "zh-Hant", MonitoringEnabled = false }, cts.Token));

        var actualBytes = await File.ReadAllBytesAsync(configPath);
        Assert.Equal(expectedBytes, actualBytes);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
    }

    [Fact]
    public async Task SaveAsync_WhenCanceledAfterTempWrite_RemovesTempFileAndPreservesDestinationBytes()
    {
        using var directory = new TemporaryDirectory();
        var configPath = directory.GetPath("config.json");
        var baselineStore = new ConfigStore(configPath);
        await baselineStore.SaveAsync(new AppConfig { Language = "en-US", LastSelectedMonitorId = "initial" });
        var expectedBytes = await File.ReadAllBytesAsync(configPath);

        using var cts = new CancellationTokenSource();
        string? observedTempPath = null;
        var cancelingStore = new ConfigStore(
            configPath,
            replaceFile: null,
            beforeReplace: tempPath =>
            {
                observedTempPath = tempPath;
                Assert.True(File.Exists(tempPath));
                cts.Cancel();
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelingStore.SaveAsync(new AppConfig { Language = "zh-Hant", LastSelectedMonitorId = "mutated" }, cts.Token));

        Assert.NotNull(observedTempPath);
        Assert.False(File.Exists(observedTempPath));
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(configPath));
    }

    [Fact]
    public async Task SaveAsync_WhenReplacementFails_PreservesPreviousFileAndRemovesTempFile()
    {
        using var directory = new TemporaryDirectory();
        var configPath = directory.GetPath("config.json");
        var baselineStore = new ConfigStore(configPath);
        await baselineStore.SaveAsync(new AppConfig
        {
            Language = "en-US",
            Rules = [new UsbTriggerRule { Vid = "1234", Pid = "5678" }],
        });
        var expectedBytes = await File.ReadAllBytesAsync(configPath);

        string? createdTempPath = null;
        var failingStore = new ConfigStore(
            configPath,
            replaceFile: (tempPath, _) =>
            {
                createdTempPath = tempPath;
                Assert.True(File.Exists(tempPath));
                throw new IOException("Simulated atomic replace failure.");
            });

        await Assert.ThrowsAsync<IOException>(() =>
            failingStore.SaveAsync(new AppConfig { Language = "zh-Hant" }));

        Assert.NotNull(createdTempPath);
        Assert.False(File.Exists(createdTempPath));
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(configPath));

        var reloaded = await baselineStore.LoadAsync();
        Assert.Equal("en-US", reloaded.Language);
        Assert.Single(reloaded.Rules);
    }

    [Fact]
    public async Task SaveAsync_SerializesImmutableSnapshotImmuneToCallerMutationsMidSave()
    {
        using var directory = new TemporaryDirectory();
        var configPath = directory.GetPath("config.json");
        var callerConfig = new AppConfig
        {
            Language = "en-US",
            Rules =
            [
                new UsbTriggerRule
                {
                    Vid = "AAAA",
                    Pid = "BBBB",
                    OnAdded = new UsbEventAction { MonitorId = "mon-original", InputSource = 0x0F },
                },
            ],
        };

        var enteredBeforeReplace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReplace = new ManualResetEventSlim(false);
        var store = new ConfigStore(
            configPath,
            replaceFile: null,
            beforeReplace: _ =>
            {
                enteredBeforeReplace.TrySetResult();
                allowReplace.Wait(TimeSpan.FromSeconds(5));
            });

        var saveTask = Task.Run(() => store.SaveAsync(callerConfig));
        await enteredBeforeReplace.Task.WaitAsync(TimeSpan.FromSeconds(5));

        callerConfig.Language = "zh-Hant";
        callerConfig.Rules[0].OnAdded!.MonitorId = "mon-mutated";
        callerConfig.Rules[0].OnAdded!.InputSource = 0x12;
        callerConfig.Rules.Add(new UsbTriggerRule { Vid = "CCCC", Pid = "DDDD" });

        allowReplace.Set();
        await saveTask;

        var loaded = await store.LoadAsync();
        Assert.Equal("en-US", loaded.Language);
        var savedRule = Assert.Single(loaded.Rules);
        Assert.Equal("AAAA", savedRule.Vid);
        Assert.Equal("mon-original", savedRule.OnAdded?.MonitorId);
        Assert.Equal((ushort)0x0F, savedRule.OnAdded?.InputSource);
    }

    [Fact]
    public async Task SaveAsync_ConcurrentSavesThroughOneStore_ProduceCompleteLastWriterResult()
    {
        using var directory = new TemporaryDirectory();
        var configPath = directory.GetPath("config.json");
        var commitOrder = new List<string>();
        var orderGate = new object();

        var store = new ConfigStore(
            configPath,
            replaceFile: (sourcePath, destinationPath) =>
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(sourcePath));
                var marker = doc.RootElement.GetProperty("lastSelectedMonitorId").GetString()!;
                lock (orderGate)
                {
                    commitOrder.Add(marker);
                }

                File.Move(sourcePath, destinationPath, overwrite: true);
            });

        var tasks = Enumerable.Range(0, 16)
            .Select(index => Task.Run(() => store.SaveAsync(new AppConfig
            {
                Language = index % 2 == 0 ? "en-US" : "zh-Hant",
                LastSelectedMonitorId = $"writer-{index}",
                LastInputSource = (ushort)(index + 1),
                Rules = [new UsbTriggerRule { Vid = $"{index:X4}", Pid = "9999" }],
            })))
            .ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(16, commitOrder.Count);
        var lastWriterId = commitOrder[^1];
        var lastWriterIndex = int.Parse(lastWriterId["writer-".Length..]);

        var finalConfig = await store.LoadAsync();
        Assert.Equal(lastWriterId, finalConfig.LastSelectedMonitorId);
        Assert.Equal((ushort)(lastWriterIndex + 1), finalConfig.LastInputSource);
        Assert.Equal(lastWriterIndex % 2 == 0 ? "en-US" : "zh-Hant", finalConfig.Language);
        var rule = Assert.Single(finalConfig.Rules);
        Assert.Equal($"{lastWriterIndex:X4}", rule.Vid);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
    }

    [Fact]
    public async Task SaveAsync_ConcurrentSavesAcrossSeparateStoreInstances_CoordinateViaLockFile()
    {
        using var directory = new TemporaryDirectory();
        var configPath = directory.GetPath("config.json");
        var storeA = new ConfigStore(configPath);
        var storeB = new ConfigStore(configPath);

        var tasks = Enumerable.Range(0, 10)
            .Select(index =>
            {
                var targetStore = index % 2 == 0 ? storeA : storeB;
                return Task.Run(() => targetStore.SaveAsync(new AppConfig
                {
                    Language = index % 2 == 0 ? "en-US" : "zh-Hant",
                    LastSelectedMonitorId = $"cross-instance-{index}",
                }));
            })
            .ToArray();

        await Task.WhenAll(tasks);

        var loaded = await storeA.LoadAsync();
        Assert.StartsWith("cross-instance-", loaded.LastSelectedMonitorId);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
    }
}
