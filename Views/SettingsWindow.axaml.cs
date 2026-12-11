using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using PortPilot_Project.Config;
using PortPilot_Project.Utils;
using PortPilot_Project.ViewModels;

namespace PortPilot_Project.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
        : this(new ConfigStore(), onLanguageSaved: null)
    {
    }

    public SettingsWindow(ConfigStore configStore, Action<string>? onLanguageSaved = null)
    {
        InitializeComponent();

        var vm = new SettingsWindowViewModel(
            configStore,
            ShowRestartPromptAsync,
            ShowErrorPromptAsync,
            onLanguageSaved);
        vm.RequestClose += _ => Close();
        DataContext = vm;
    }

    private async Task ShowErrorPromptAsync(string message)
    {
        await MessageBoxWindow.ShowOkAsync(
            this,
            PortPilot_Project.Properties.Resources.Common_Error,
            message,
            PortPilot_Project.Properties.Resources.Common_Ok);
    }

    private async Task<bool> ShowRestartPromptAsync()
    {
        var owner = this;
        var result = await MessageBoxWindow.ShowOkRestartAsync(
            owner,
            PortPilot_Project.Properties.Resources.Settings_Title,
            PortPilot_Project.Properties.Resources.Msg_LanguageChangedRestart,
            PortPilot_Project.Properties.Resources.Common_Ok,
            PortPilot_Project.Properties.Resources.Common_RestartNow);

        if (result == MessageBoxWindowResult.RestartNow)
        {
            AppRestart.RestartApplication();
            return true;
        }

        return false;
    }
}
