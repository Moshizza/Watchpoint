using MQTTnet.Client;
using MQTTnet.Protocol;

namespace Watchpoint.Integration.Mqtt;

/// <summary>
/// The messages received and not processed yet, processed one at a time in the order received (C-MQTT §6.2). QoS 0 messages are
/// bounded by number and by payload bytes, the oldest going first; QoS 1/2 messages are never dropped here, the broker's
/// in-flight window bounds them.
/// </summary>
internal sealed class IncomingQueue(Func<MqttApplicationMessageReceivedEventArgs, Task> process, int maxMessages, long maxBytes,
    Action dropped, Action<Exception> failed)
{
    public const long DefaultMaxBytes = 64 * 1024 * 1024;

    private readonly Lock _lock = new();
    private readonly LinkedList<MqttApplicationMessageReceivedEventArgs> _items = new();
    private int _messages;
    private long _bytes;
    private bool _draining;
    private Task _drain = Task.CompletedTask;
    private long _done;
    private long _doneSeen = -1;

    /// <summary>Gets the messages that wait (tests).</summary>
    public int Waiting
    {
        get
        {
            lock (_lock)
            {
                return _items.Count;
            }
        }
    }

    public void Add(MqttApplicationMessageReceivedEventArgs e)
    {
        // The library must not acknowledge when its handler returns: processing does, once the reports are durable.
        e.AutoAcknowledge = false;
        var lost = 0;
        lock (_lock)
        {
            _items.AddLast(e);
            Count(e, 1);
            var node = _items.First;
            while (node is not null && (_messages > maxMessages || (_bytes > maxBytes && _messages > 1)))
            {
                var next = node.Next;
                if (IsQos0(node.Value))
                {
                    Count(node.Value, -1);
                    _items.Remove(node);
                    lost++;
                }

                node = next;
            }

            if (!_draining)
            {
                _draining = true;
                _drain = Task.Run(DrainAsync);
            }
        }

        for (; lost > 0; lost--)
        {
            dropped();
        }
    }

    /// <summary>Whether messages are processed, or none waits: false when the same one is being processed as at the last call.</summary>
    public bool MovesOn()
    {
        lock (_lock)
        {
            var moves = !_draining || _done != _doneSeen;
            _doneSeen = _done;
            return moves;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _items.Clear();
            _messages = 0;
            _bytes = 0;
        }
    }

    /// <summary>Drops what waits; the task ends when the message being processed is done.</summary>
    public Task ClearAsync()
    {
        lock (_lock)
        {
            Clear();
            return _drain;
        }
    }

    private static bool IsQos0(MqttApplicationMessageReceivedEventArgs e) =>
        e.ApplicationMessage.QualityOfServiceLevel == MqttQualityOfServiceLevel.AtMostOnce;

    private void Count(MqttApplicationMessageReceivedEventArgs e, int sign)
    {
        if (IsQos0(e))
        {
            _messages += sign;
            _bytes += sign * e.ApplicationMessage.PayloadSegment.Count;
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            MqttApplicationMessageReceivedEventArgs next;
            lock (_lock)
            {
                if (_items.First is not { } first)
                {
                    _draining = false;
                    return;
                }

                next = first.Value;
                _items.RemoveFirst();
                Count(next, -1);
            }

            try
            {
                await process(next).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failed(ex);
            }

            lock (_lock)
            {
                _done++;
            }
        }
    }
}
