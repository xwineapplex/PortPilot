using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using PortPilot_Project.Abstractions;

namespace PortPilot_Project.ViewModels;

/// <summary>
/// Buffer USB changes from concurrent watchers for one consumer per monitoring session.
/// </summary>
internal sealed class UsbEventQueue
{
    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly LinkedList<UsbDeviceChangedEventArgs> _pending = new();
    private readonly Dictionary<(string, UsbDeviceChangeType), LinkedListNode<UsbDeviceChangedEventArgs>>
        _index = new();

    // Keep one signal in the channel while the queue has work.
    private readonly Channel<byte> _ready = Channel.CreateBounded<byte>(1);
    private bool _completed;
    private long _droppedCount;
    private long _coalescedCount;

    internal UsbEventQueue(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
    }

    internal int Count
    {
        get { lock (_gate) return _pending.Count; }
    }

    internal long DroppedCount
    {
        get { lock (_gate) return _droppedCount; }
    }

    internal long CoalescedCount
    {
        get { lock (_gate) return _coalescedCount; }
    }

    /// <summary>
    /// Keep the latest pending change per device and direction, evicting the oldest on overflow.
    /// </summary>
    /// <returns>Return false if the monitoring session has ended.</returns>
    internal bool TryEnqueue(UsbDeviceChangedEventArgs item)
    {
        lock (_gate)
        {
            if (_completed)
                return false;

            // Preserve both directions for rules that act only on insertion or only on removal.
            var key = (item.Device.DeviceId, item.ChangeType);
            if (_index.TryGetValue(key, out var node))
            {
                _pending.Remove(node);
                node.Value = item;
                _pending.AddLast(node);
                _coalescedCount++;
                return true;
            }

            if (_pending.Count == _capacity)
            {
                RemoveFirst();
                _droppedCount++;
            }

            _index.Add(key, _pending.AddLast(item));
            if (_pending.Count == 1)
                _ready.Writer.TryWrite(0);
            return true;
        }
    }

    /// <summary>
    /// Wait for the oldest pending change or return null when the session ends.
    /// </summary>
    internal async ValueTask<UsbDeviceChangedEventArgs?> DequeueAsync(CancellationToken cancellationToken)
    {
        if (!await _ready.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            return null;

        lock (_gate)
        {
            if (_completed)
                return null;

            var item = RemoveFirst();
            if (_pending.Count == 0)
                _ready.Reader.TryRead(out _);
            return item;
        }
    }

    /// <summary>
    /// Discard stale changes and wake the consumer when monitoring stops.
    /// </summary>
    internal void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            _pending.Clear();
            _index.Clear();
            _ready.Writer.TryComplete();
        }
    }

    private UsbDeviceChangedEventArgs RemoveFirst()
    {
        var item = _pending.First!.Value;
        _pending.RemoveFirst();
        _index.Remove((item.Device.DeviceId, item.ChangeType));
        return item;
    }
}
