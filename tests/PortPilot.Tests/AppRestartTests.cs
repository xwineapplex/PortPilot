using PortPilot_Project.Utils;

namespace PortPilot.Tests;

public sealed class AppRestartTests
{
    [Fact]
    public void RestartsDirectlyAndReleasesProcessBeforeShutdown()
    {
        const string path = "/opt/Port Pilot/PortPilot";
        using var process = new ProcessHandle();
        var shutdown = false;

        AppRestart.RestartApplication(path, info =>
        {
            Assert.Equal(path, info.FileName);
            Assert.False(info.UseShellExecute);
            return process;
        }, () =>
        {
            Assert.True(process.Disposed);
            shutdown = true;
        });

        Assert.True(shutdown);
    }

    [Fact]
    public void MissingExecutablePathDoesNotLaunchOrShutDown()
    {
        var started = false;
        var shutdown = false;

        Assert.Throws<ArgumentException>(() => AppRestart.RestartApplication(" ", _ =>
        {
            started = true;
            return null;
        }, () => shutdown = true));

        Assert.False(started);
        Assert.False(shutdown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LaunchFailureKeepsCurrentInstanceRunning(bool throws)
    {
        var shutdown = false;
        Assert.Throws<InvalidOperationException>(() => AppRestart.RestartApplication(
            "/opt/PortPilot",
            _ => throws ? throw new InvalidOperationException("Simulated launch failure.") : null,
            () => shutdown = true));

        Assert.False(shutdown);
    }

    private sealed class ProcessHandle : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}
