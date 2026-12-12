using PortPilot_Project.Abstractions;
using PortPilot_Project.ViewModels;

namespace PortPilot.Tests;

public sealed class UsbEventQueueTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RejectsNonPositiveCapacity(int capacity)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new UsbEventQueue(capacity));

    [Fact]
    public async Task DeliversBothDirectionsInOrderAndWakesAgainAfterDraining()
    {
        var queue = new UsbEventQueue(2);
        var added = Change("A");
        var removed = Change("A", UsbDeviceChangeType.Removed);
        var waiting = ReadAsync(queue);

        Assert.True(queue.TryEnqueue(added));
        Assert.True(queue.TryEnqueue(removed));
        Assert.Same(added, await waiting);
        Assert.Same(removed, await ReadAsync(queue));

        var next = ReadAsync(queue);
        Assert.False(next.IsCompleted);
        Assert.True(queue.TryEnqueue(added));
        Assert.Same(added, await next);
        Assert.Equal(0, queue.Count);
        Assert.Equal(0, queue.DroppedCount);
        Assert.Equal(0, queue.CoalescedCount);
    }

    [Fact]
    public async Task CoalescesByDeviceAndDirectionInLastOccurrenceOrderBeforeEviction()
    {
        var queue = new UsbEventQueue(3);
        var secondDevice = Change("B");
        var removed = Change("A", UsbDeviceChangeType.Removed);
        var reconnected = Change("A");

        queue.TryEnqueue(Change("A"));
        queue.TryEnqueue(secondDevice);
        queue.TryEnqueue(removed);
        queue.TryEnqueue(reconnected);

        Assert.Equal(3, queue.Count);
        Assert.Equal(1, queue.CoalescedCount);
        Assert.Equal(0, queue.DroppedCount);
        Assert.Same(secondDevice, await ReadAsync(queue));
        Assert.Same(removed, await ReadAsync(queue));
        Assert.Same(reconnected, await ReadAsync(queue));
    }

    [Fact]
    public async Task OverflowEvictsOldestAndAllowsEvictedDeviceToReturn()
    {
        var queue = new UsbEventQueue(2);
        var third = Change("C");
        var latest = Change("A");

        queue.TryEnqueue(Change("A"));
        queue.TryEnqueue(Change("B"));
        queue.TryEnqueue(third);
        queue.TryEnqueue(latest);

        Assert.Equal(2, queue.Count);
        Assert.Equal(2, queue.DroppedCount);
        Assert.Equal(0, queue.CoalescedCount);
        Assert.Same(third, await ReadAsync(queue));
        Assert.Same(latest, await ReadAsync(queue));
    }

    [Fact]
    public async Task CanceledWaitLeavesNextEventAvailable()
    {
        var queue = new UsbEventQueue(1);
        using var cancellation = new CancellationTokenSource();
        var waiting = ReadAsync(queue, cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var item = Change("A");
        Assert.True(queue.TryEnqueue(item));
        Assert.Same(item, await ReadAsync(queue));
    }

    [Fact]
    public async Task CompletionWakesBlockedConsumerAndRejectsLaterEvents()
    {
        var queue = new UsbEventQueue(1);
        var waiting = ReadAsync(queue);
        Assert.False(waiting.IsCompleted);
        queue.Complete();
        queue.Complete();

        Assert.Null(await waiting);
        Assert.False(queue.TryEnqueue(Change("A")));
        Assert.Null(await ReadAsync(queue));
    }

    [Fact]
    public async Task CompletionDiscardsPendingEvents()
    {
        var queue = new UsbEventQueue(2);
        queue.TryEnqueue(Change("A"));
        queue.TryEnqueue(Change("B"));
        queue.Complete();

        Assert.Equal(0, queue.Count);
        Assert.Null(await ReadAsync(queue));
    }

    [Fact]
    public async Task ConcurrentBurstsRetainExactlyOnePendingChangePerDeviceAndDirection()
    {
        const int capacity = 8;
        const int producers = 4;
        const int iterations = 1000;
        var queue = new UsbEventQueue(capacity);
        var writers = Enumerable.Range(0, producers).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < iterations; i++)
            {
                var deviceId = $"device-{i % 4}";
                queue.TryEnqueue(Change(deviceId));
                queue.TryEnqueue(Change(deviceId, UsbDeviceChangeType.Removed));
            }
        }));

        await Task.WhenAll(writers).WaitAsync(Timeout);
        Assert.Equal(capacity, queue.Count);
        Assert.Equal(0, queue.DroppedCount);
        Assert.Equal(producers * iterations * 2 - capacity, queue.CoalescedCount);

        var seen = new HashSet<(string, UsbDeviceChangeType)>();
        for (var i = 0; i < capacity; i++)
        {
            var item = await ReadAsync(queue);
            Assert.NotNull(item);
            Assert.True(seen.Add((item.Device.DeviceId, item.ChangeType)));
        }
        Assert.Equal(0, queue.Count);
    }

    private static Task<UsbDeviceChangedEventArgs?> ReadAsync(
        UsbEventQueue queue, CancellationToken cancellationToken = default)
        => queue.DequeueAsync(cancellationToken).AsTask().WaitAsync(Timeout, CancellationToken.None);

    private static UsbDeviceChangedEventArgs Change(
        string deviceId, UsbDeviceChangeType changeType = UsbDeviceChangeType.Added)
        => new(changeType, new UsbDeviceInfo(deviceId, null, "046D", "C534"));
}
