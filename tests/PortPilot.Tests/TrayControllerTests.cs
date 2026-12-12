using System.ComponentModel;
using PortPilot_Project.Tray;
using PortPilot_Project.ViewModels;

namespace PortPilot.Tests;

public sealed class TrayControllerTests
{
    [Fact]
    public void RepeatedInitializationSubscribesOnceAndOnlyMonitoringRefreshesTheMenu()
    {
        var source = new PropertySource();
        using var icon = new FakeIcon();
        var pending = new Queue<Action>();
        var created = 0;
        var refreshed = 0;
        using var controller = new AvaloniaTrayController(() =>
        {
            created++;
            return (source, icon, () => refreshed++);
        }, pending.Enqueue);

        controller.Initialize();
        controller.Initialize();
        source.Raise(nameof(MainWindowViewModel.Status));
        source.Raise(nameof(MainWindowViewModel.IsMonitoringEnabled));

        Assert.Equal(1, created);
        Assert.Equal(1, source.SubscriberCount);
        Assert.Single(pending);
        pending.Dequeue()();
        Assert.Equal(1, refreshed);
    }

    [Fact]
    public void DisposalUnsubscribesOnceAndIgnoresQueuedAndFutureUpdates()
    {
        var source = new PropertySource();
        using var icon = new FakeIcon();
        var pending = new Queue<Action>();
        var refreshed = 0;
        using var controller = new AvaloniaTrayController(
            () => (source, icon, () => refreshed++), pending.Enqueue);
        controller.Initialize();
        source.Raise(nameof(MainWindowViewModel.IsMonitoringEnabled));
        var delayed = Assert.Single(pending);
        pending.Clear();

        controller.Dispose();
        controller.Dispose();
        controller.Initialize();
        delayed();
        source.Raise(nameof(MainWindowViewModel.IsMonitoringEnabled));
        controller.ShowWindow();
        controller.HideWindow();
        controller.ExitApplication();

        Assert.Equal(0, source.SubscriberCount);
        Assert.Equal(1, icon.DisposeCount);
        Assert.Equal(0, refreshed);
        Assert.Empty(pending);
    }

    [Fact]
    public void FailedIconCreationAllowsInitializationRetry()
    {
        var source = new PropertySource();
        using var icon = new FakeIcon();
        var attempts = 0;
        using var controller = new AvaloniaTrayController(() =>
        {
            if (++attempts == 1)
                throw new InvalidOperationException("Simulated tray creation failure.");
            return (source, icon, () => { });
        }, action => action());

        Assert.Throws<InvalidOperationException>(controller.Initialize);
        Assert.Equal(0, source.SubscriberCount);
        controller.Initialize();
        Assert.Equal(1, source.SubscriberCount);
        controller.Dispose();
        Assert.Equal(1, icon.DisposeCount);
    }

    [Fact]
    public void ShutdownDuringIconCreationReleasesTheIconWithoutSubscribing()
    {
        var source = new PropertySource();
        using var icon = new FakeIcon();
        Action? shutdown = null;
        using var controller = new AvaloniaTrayController(() =>
        {
            shutdown?.Invoke();
            return (source, icon, () => { });
        }, action => action());
        shutdown = controller.Dispose;

        controller.Initialize();

        Assert.Equal(0, source.SubscriberCount);
        Assert.Equal(1, icon.DisposeCount);
    }

    private sealed class PropertySource : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        internal int SubscriberCount => PropertyChanged?.GetInvocationList().Length ?? 0;

        internal void Raise(string propertyName)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private sealed class FakeIcon : IDisposable
    {
        internal int DisposeCount { get; private set; }

        public void Dispose() => DisposeCount++;
    }
}
