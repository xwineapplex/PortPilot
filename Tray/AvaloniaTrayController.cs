using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Threading;
using PortPilot_Project.Abstractions;
using PortPilot_Project.Properties;
using PortPilot_Project.ViewModels;
using PortPilot_Project.Views;

namespace PortPilot_Project.Tray;

public sealed class AvaloniaTrayController : ITrayController
{
    /// <summary>
    /// Create the tray icon and its monitoring menu binding when a desktop is available.
    /// </summary>
    internal delegate (INotifyPropertyChanged ViewModel, IDisposable Icon, Action Refresh)? TrayFactory();

    private TrayFactory? _createTray;
    private readonly Action<Action> _post;
    private INotifyPropertyChanged? _viewModel;
    private IDisposable? _trayIcon;
    private Action? _refreshMonitoring;
    private volatile bool _disposed;

    public AvaloniaTrayController(Func<MainWindowViewModel> getViewModel)
    {
        _createTray = () => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
            ? CreateTrayIcon(getViewModel())
            : null;
        _post = action => Dispatcher.UIThread.Post(action);
    }

    internal AvaloniaTrayController(TrayFactory createTray, Action<Action> post)
    {
        _createTray = createTray;
        _post = post;
    }

    public void Initialize()
    {
        if (_createTray?.Invoke() is not { } tray)
            return;

        if (_disposed)
        {
            tray.Icon.Dispose();
            return;
        }

        _createTray = null;
        _trayIcon = tray.Icon;
        _refreshMonitoring = tray.Refresh;
        _viewModel = tray.ViewModel;
        _viewModel.PropertyChanged += OnPropertyChanged;
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsMonitoringEnabled))
            Post(() => _refreshMonitoring?.Invoke());
    }

    private void Post(Action action)
    {
        if (_disposed)
            return;

        _post(() =>
        {
            if (!_disposed)
                action();
        });
    }

    private static string GetMonitoringHeader(bool enabled)
        => enabled ? Resources.Tray_Menu_MonitoringActive : Resources.Tray_Menu_MonitoringInactive;

    private (INotifyPropertyChanged, IDisposable, Action) CreateTrayIcon(MainWindowViewModel vm)
    {
        var menu = new NativeMenu();

        var open = new NativeMenuItem(Resources.Tray_Menu_Open)
        {
            Command = vm.ShowWindowCommand,
        };

        var monitoring = new NativeMenuItem(GetMonitoringHeader(vm.IsMonitoringEnabled))
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = vm.IsMonitoringEnabled,
            Command = vm.ToggleMonitoringActiveCommand,
        };

        var exit = new NativeMenuItem(Resources.Tray_Menu_Exit)
        {
            Command = vm.ExitApplicationCommand,
        };

        menu.Items.Add(open);
        menu.Items.Add(monitoring);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exit);

        void RefreshMonitoring()
        {
            monitoring.IsChecked = vm.IsMonitoringEnabled;
            monitoring.Header = GetMonitoringHeader(vm.IsMonitoringEnabled);
        }

        var icon = new TrayIcon();
        try
        {
            icon.ToolTipText = Resources.Tray_Tooltip_Running;
            icon.Icon = LoadTrayWindowIcon();
            icon.Clicked += (_, _) => ShowWindow();
            icon.Menu = menu;
            icon.IsVisible = true;
            return (vm, icon, RefreshMonitoring);
        }
        catch
        {
            icon.Dispose();
            throw;
        }
    }

    private static WindowIcon? LoadTrayWindowIcon()
    {
        try
        {
            var assemblyName = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
            var uri = new Uri($"avares://{assemblyName}/Assets/PortPilot.ico");
            using var stream = AssetLoader.Open(uri);
            return new WindowIcon(stream);
        }
        catch
        {
            return null;
        }
    }

    public void ShowWindow()
    {
        Post(() =>
        {
            var win = MainWindow.Current;
            if (win is null)
                return;

            if (!win.IsVisible)
                win.Show();

            win.WindowState = WindowState.Normal;
            win.Activate();
        });
    }

    public void HideWindow()
    {
        Post(() => MainWindow.Current?.Hide());
    }

    public void ExitApplication()
    {
        Post(() =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _createTray = null;
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnPropertyChanged;
        _viewModel = null;
        _refreshMonitoring = null;
        var icon = _trayIcon;
        _trayIcon = null;
        icon?.Dispose();
    }
}
