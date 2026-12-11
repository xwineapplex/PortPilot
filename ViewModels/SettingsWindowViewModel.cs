using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortPilot_Project.Config;
using PortPilot_Project.Properties;

namespace PortPilot_Project.ViewModels;

/// <summary>
/// Manage language selection and failure-safe persistence for the Settings dialog.
/// </summary>
public sealed partial class SettingsWindowViewModel : ObservableObject
{
    private readonly Func<CancellationToken, Task<AppConfig>> _loadConfigAsync;
    private readonly Func<AppConfig, CancellationToken, Task> _saveConfigAsync;
    private readonly Func<Task<bool>> _showRestartPromptAsync;
    private readonly Func<string, Task> _showErrorAsync;
    private readonly Action<string>? _onLanguageSaved;

    private string _initialLanguage = "auto";

    public ObservableCollection<LanguageOption> AvailableLanguages { get; } = new();

    [ObservableProperty]
    private LanguageOption? selectedLanguage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private bool isInitialized;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private bool isSaving;

    [ObservableProperty]
    private string? errorMessage;

    internal Task InitializationTask { get; }

    public event Action<bool?>? RequestClose;

    /// <summary>
    /// Initialize the Settings view model backed by a configuration store.
    /// </summary>
    /// <param name="configStore">Provide the configuration store used to load and save.</param>
    /// <param name="showRestartPromptAsync">Prompt the user to restart when language changes.</param>
    /// <param name="showErrorAsync">Display a localized error message when saving fails.</param>
    /// <param name="onLanguageSaved">Synchronize the saved language with in-memory state.</param>
    public SettingsWindowViewModel(
        ConfigStore configStore,
        Func<Task<bool>> showRestartPromptAsync,
        Func<string, Task>? showErrorAsync = null,
        Action<string>? onLanguageSaved = null)
        : this(
            (configStore ?? throw new ArgumentNullException(nameof(configStore))).LoadAsync,
            configStore.SaveAsync,
            showRestartPromptAsync,
            showErrorAsync,
            onLanguageSaved)
    {
    }

    internal SettingsWindowViewModel(
        Func<CancellationToken, Task<AppConfig>> loadConfigAsync,
        Func<AppConfig, CancellationToken, Task> saveConfigAsync,
        Func<Task<bool>> showRestartPromptAsync,
        Func<string, Task>? showErrorAsync = null,
        Action<string>? onLanguageSaved = null)
    {
        ArgumentNullException.ThrowIfNull(loadConfigAsync);
        ArgumentNullException.ThrowIfNull(saveConfigAsync);
        ArgumentNullException.ThrowIfNull(showRestartPromptAsync);

        _loadConfigAsync = loadConfigAsync;
        _saveConfigAsync = saveConfigAsync;
        _showRestartPromptAsync = showRestartPromptAsync;
        _showErrorAsync = showErrorAsync ?? (static _ => Task.CompletedTask);
        _onLanguageSaved = onLanguageSaved;

        AvailableLanguages.Add(new LanguageOption(Resources.Enum_Lang_Auto, "auto"));
        AvailableLanguages.Add(new LanguageOption(Resources.Enum_Lang_English, "en-US"));
        AvailableLanguages.Add(new LanguageOption(Resources.Enum_Lang_ZhHant, "zh-Hant"));

        InitializationTask = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            var config = await _loadConfigAsync(CancellationToken.None);
            _initialLanguage = Normalize(config.Language);
            SelectedLanguage = AvailableLanguages.FirstOrDefault(o => o.CultureCode == _initialLanguage)
                               ?? AvailableLanguages.FirstOrDefault(o => o.CultureCode == "auto")
                               ?? AvailableLanguages.FirstOrDefault();
        }
        catch
        {
            _initialLanguage = "auto";
            SelectedLanguage = AvailableLanguages.FirstOrDefault(o => o.CultureCode == "auto")
                               ?? AvailableLanguages.FirstOrDefault();
        }
        finally
        {
            IsInitialized = true;
        }
    }

    private bool CanSave() => IsInitialized && !IsSaving;

    [RelayCommand]
    private void Cancel()
    {
        RequestClose?.Invoke(false);
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (!CanSave())
            return;

        IsSaving = true;
        ErrorMessage = null;

        try
        {
            var selected = SelectedLanguage?.CultureCode ?? "auto";
            var normalized = Normalize(selected);

            var config = await _loadConfigAsync(cancellationToken);
            config.Language = normalized;
            await _saveConfigAsync(config, cancellationToken);

            _onLanguageSaved?.Invoke(normalized);

            var changed = !string.Equals(
                Normalize(_initialLanguage),
                normalized,
                StringComparison.OrdinalIgnoreCase);
            _initialLanguage = normalized;

            if (changed)
            {
                await _showRestartPromptAsync();
            }

            RequestClose?.Invoke(true);
        }
        catch (OperationCanceledException)
        {
            var message = Resources.Msg_Error_SettingsSaveCanceled;
            ErrorMessage = message;
            await ReportErrorSafelyAsync(message);
        }
        catch (Exception ex)
        {
            var message = string.Format(
                CultureInfo.CurrentUICulture,
                Resources.Msg_Error_SettingsSaveFailed,
                ex.Message);
            ErrorMessage = message;
            await ReportErrorSafelyAsync(message);
        }
        finally
        {
            IsSaving = false;
        }
    }

    private async Task ReportErrorSafelyAsync(string message)
    {
        try
        {
            await _showErrorAsync(message);
        }
        catch
        {
            // Prevent dialog callbacks from throwing unobserved exceptions onto the UI context.
        }
    }

    private static string Normalize(string? value)
    {
        var v = (value ?? "auto").Trim();
        return string.IsNullOrWhiteSpace(v) ? "auto" : v;
    }
}

public sealed record LanguageOption(string DisplayName, string CultureCode);
