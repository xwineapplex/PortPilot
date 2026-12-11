using System.Globalization;
using PortPilot_Project.Config;
using PortPilot_Project.Properties;
using PortPilot_Project.ViewModels;
using PortPilot.Tests.Support;
using PortPilot.Tests.TestDoubles;

namespace PortPilot.Tests;

public sealed class SettingsWindowViewModelTests
{
    [Fact]
    public async Task SaveCommand_IsDisabledUntilAsynchronousInitializationCompletes()
    {
        var loadGate = new TaskCompletionSource<AppConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new SettingsWindowViewModel(
            loadConfigAsync: _ => loadGate.Task,
            saveConfigAsync: (_, _) => Task.CompletedTask,
            showRestartPromptAsync: () => Task.FromResult(false));

        Assert.False(vm.IsInitialized);
        Assert.False(vm.SaveCommand.CanExecute(null));

        loadGate.SetResult(new AppConfig { Language = "zh-Hant" });
        await vm.InitializationTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(vm.IsInitialized);
        Assert.True(vm.SaveCommand.CanExecute(null));
        Assert.Equal("zh-Hant", vm.SelectedLanguage?.CultureCode);
    }

    [Fact]
    public async Task SaveCommand_WhenConfigFileIsCorrupt_ReportsLocalizedErrorWithoutClosingOrRestarting()
    {
        using var directory = new TemporaryDirectory();
        var configPath = directory.GetPath("config.json");
        await File.WriteAllTextAsync(configPath, "{ invalid json content");
        var store = new ConfigStore(configPath);

        var restartCalled = false;
        var closeRequested = false;
        var reportedErrors = new List<string>();

        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-Hant");

            var vm = new SettingsWindowViewModel(
                store,
                showRestartPromptAsync: () =>
                {
                    restartCalled = true;
                    return Task.FromResult(true);
                },
                showErrorAsync: message =>
                {
                    reportedErrors.Add(message);
                    return Task.CompletedTask;
                });
            vm.RequestClose += _ => closeRequested = true;

            await vm.InitializationTask.WaitAsync(TimeSpan.FromSeconds(2));
            vm.SelectedLanguage = vm.AvailableLanguages.Single(l => l.CultureCode == "en-US");

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.False(closeRequested);
            Assert.False(restartCalled);
            var error = Assert.Single(reportedErrors);
            Assert.StartsWith("儲存設定失敗：", error);
            Assert.Equal(error, vm.ErrorMessage);
            Assert.Equal("{ invalid json content", await File.ReadAllTextAsync(configPath));
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public async Task SaveCommand_WhenPermissionDenied_ReportsLocalizedErrorAndKeepsWindowOpen()
    {
        using var directory = new TemporaryDirectory();
        var configPath = directory.GetPath("config.json");
        var initialStore = new ConfigStore(configPath);
        await initialStore.SaveAsync(new AppConfig { Language = "en-US" });

        var failingStore = new ConfigStore(
            configPath,
            replaceFile: (_, _) => throw new UnauthorizedAccessException("Access to config.json is denied."));

        var restartCalled = false;
        var closeRequested = false;
        var syncedLanguages = new List<string>();
        var reportedErrors = new List<string>();

        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");

            var vm = new SettingsWindowViewModel(
                failingStore,
                showRestartPromptAsync: () =>
                {
                    restartCalled = true;
                    return Task.FromResult(true);
                },
                showErrorAsync: message =>
                {
                    reportedErrors.Add(message);
                    return Task.CompletedTask;
                },
                onLanguageSaved: syncedLanguages.Add);
            vm.RequestClose += _ => closeRequested = true;

            await vm.InitializationTask.WaitAsync(TimeSpan.FromSeconds(2));
            vm.SelectedLanguage = vm.AvailableLanguages.Single(l => l.CultureCode == "zh-Hant");

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.False(closeRequested);
            Assert.False(restartCalled);
            Assert.Empty(syncedLanguages);
            var error = Assert.Single(reportedErrors);
            Assert.StartsWith("Failed to save settings:", error);
            Assert.Contains("Access to config.json is denied.", error);
            Assert.Equal(error, vm.ErrorMessage);
            Assert.Equal("en-US", (await initialStore.LoadAsync()).Language);
            Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public async Task SaveCommand_WhenCanceledMidSave_ReportsLocalizedCancellationWithoutClosingOrRestarting()
    {
        var saveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeRequested = false;
        var restartCalled = false;
        var reportedErrors = new List<string>();

        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");

            var vm = new SettingsWindowViewModel(
                loadConfigAsync: _ => Task.FromResult(new AppConfig { Language = "en-US" }),
                saveConfigAsync: async (_, token) =>
                {
                    saveStarted.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                },
                showRestartPromptAsync: () =>
                {
                    restartCalled = true;
                    return Task.FromResult(false);
                },
                showErrorAsync: message =>
                {
                    reportedErrors.Add(message);
                    return Task.CompletedTask;
                });
            vm.RequestClose += _ => closeRequested = true;

            await vm.InitializationTask.WaitAsync(TimeSpan.FromSeconds(2));
            vm.SelectedLanguage = vm.AvailableLanguages.Single(l => l.CultureCode == "zh-Hant");

            var executeTask = vm.SaveCommand.ExecuteAsync(null);
            await saveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            vm.SaveCommand.Cancel();
            await executeTask.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(closeRequested);
            Assert.False(restartCalled);
            var error = Assert.Single(reportedErrors);
            Assert.Equal(Resources.Msg_Error_SettingsSaveCanceled, error);
            Assert.Equal(error, vm.ErrorMessage);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public async Task SaveCommand_OffersRestartOnlyWhenChangedLanguageIsConfirmedSaved()
    {
        using var directory = new TemporaryDirectory();
        var store = new ConfigStore(directory.GetPath("config.json"));
        await store.SaveAsync(new AppConfig { Language = "en-US" });

        var restartPromptCount = 0;
        bool? closeResult = null;
        var vm = new SettingsWindowViewModel(
            store,
            showRestartPromptAsync: () =>
            {
                restartPromptCount++;
                return Task.FromResult(false);
            });
        vm.RequestClose += result => closeResult = result;

        await vm.InitializationTask.WaitAsync(TimeSpan.FromSeconds(2));

        // Saving unchanged language does not prompt for restart.
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(0, restartPromptCount);
        Assert.Equal(true, closeResult);

        // Changing language and saving prompts for restart after persistence succeeds.
        closeResult = null;
        vm.SelectedLanguage = vm.AvailableLanguages.Single(l => l.CultureCode == "zh-Hant");
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(1, restartPromptCount);
        Assert.Equal(true, closeResult);
        Assert.Equal("zh-Hant", (await store.LoadAsync()).Language);
    }

    [Fact]
    public async Task DeferredRestartAfterLanguageSave_IsPreservedBySubsequentMainWindowViewModelSaves()
    {
        using var directory = new TemporaryDirectory();
        var configStore = new ConfigStore(directory.GetPath("config.json"));
        await configStore.SaveAsync(new AppConfig
        {
            Language = "en-US",
            MinimizeToTrayOnClose = true,
            MonitoringEnabled = false,
        });

        var monitorController = new FakeMonitorController();
        var usbWatcher = new FakeUsbWatcher();
        using var mainVm = new MainWindowViewModel(monitorController, usbWatcher, configStore);
        await mainVm.InitializationTask.WaitAsync(TimeSpan.FromSeconds(2));

        var settingsVm = mainVm.CreateSettingsViewModel(
            showRestartPromptAsync: () => Task.FromResult(false));
        await settingsVm.InitializationTask.WaitAsync(TimeSpan.FromSeconds(2));

        settingsVm.SelectedLanguage = settingsVm.AvailableLanguages.Single(l => l.CultureCode == "zh-Hant");
        await settingsVm.SaveCommand.ExecuteAsync(null);

        // Trigger a subsequent configuration save from MainWindowViewModel after deferring restart.
        await mainVm.ExitApplicationCommand.ExecuteAsync(null);

        var reloaded = await configStore.LoadAsync();
        Assert.Equal("zh-Hant", reloaded.Language);
    }
}
