using MQTTnet.Client;
using Watchpoint.Integration.Sdk.Resilience;

namespace Watchpoint.Integration.Mqtt;

/// <summary>
/// The QoS 1/2 messages whose acknowledgement waits because the sink still holds their reports (a device that is not
/// imported yet, C-MQTT §6.2). They are few on purpose: a broker stops sending to a client that leaves too many messages
/// unacknowledged (mosquitto: 20), which would stall every other device.
/// </summary>
internal sealed class HeldAcknowledgements
{
    /// <summary>The most messages that wait; half of mosquitto's default window.</summary>
    public const int MaxWaiting = 10;

    /// <summary>The most messages that wait for one topic, so that a chatty topic leaves room for others.</summary>
    public const int MaxPerTopic = 4;

    private readonly Lock _lock = new();
    private readonly List<Message> _messages = [];
    private readonly UnfinishedReports _unfinished = new();

    /// <summary>Gets the messages waiting on the current link.</summary>
    public int Waiting
    {
        get
        {
            lock (_lock)
            {
                return _messages.Count(m => m.Link is not null);
            }
        }
    }

    /// <summary>Gets the messages of an earlier link that are settled: acknowledged at once when the broker sends them again.</summary>
    public int SettledForRedelivery
    {
        get
        {
            lock (_lock)
            {
                return _messages.Count(m => m.Link is null && m.Settled);
            }
        }
    }

    /// <summary>Acknowledges a message once <paramref name="settled"/> completes; <see langword="false"/> when no more may wait.</summary>
    /// <param name="message">The message, as received.</param>
    /// <param name="settled">Completes when its reports are durable or refused; fails when they are lost.</param>
    public bool TryAdd(MqttApplicationMessageReceivedEventArgs message, Task settled)
    {
        var waiting = new Message(message);
        lock (_lock)
        {
            if (_messages.Count(m => m.Link is not null) >= MaxWaiting
                || _messages.Count(m => m.Link is not null && m.Topic == waiting.Topic) >= MaxPerTopic)
            {
                return false;
            }

            _messages.Add(waiting);
        }

        _unfinished.Add(AcknowledgeAsync(waiting, settled));
        return true;
    }

    /// <summary>
    /// Whether a message the broker sends again after a reconnect is one the sink already has: it is then acknowledged on the new
    /// link once settled, and must not be reported again.
    /// </summary>
    /// <param name="message">The message, as received.</param>
    public async ValueTask<bool> TryResumeAsync(MqttApplicationMessageReceivedEventArgs message)
    {
        if (!message.ApplicationMessage.Dup)
        {
            return false;
        }

        lock (_lock)
        {
            var known = _messages.Find(m => m.Link is null && m.Matches(message));
            if (known is null)
            {
                return false;
            }

            if (!known.Settled)
            {
                known.Link = message;
                return true;
            }

            _messages.Remove(known);
        }

        await message.AcknowledgeAsync(CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    /// <summary>The connector stops: what the sink settles in a moment is acknowledged before the link closes, or the broker sends it again.</summary>
    public Task FinishAsync() => _unfinished.FinishAsync();

    /// <summary>A new link is about to open: acknowledgements of the old one are void. What an earlier link left is forgotten.</summary>
    public void OnConnecting()
    {
        lock (_lock)
        {
            _messages.RemoveAll(m => m.Link is null);
            _messages.ForEach(m => m.Link = null);
        }
    }

    /// <summary>The broker has no session of ours: it uses the packet ids anew, so nothing of the old link is remembered.</summary>
    public void OnSessionLost()
    {
        lock (_lock)
        {
            _messages.RemoveAll(m => m.Link is null);
        }
    }

    private async Task AcknowledgeAsync(Message message, Task settled)
    {
        try
        {
            await settled.ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Whatever the failure, the reports may be lost: the broker keeps the message and sends it again.
        catch (Exception)
#pragma warning restore CA1031
        {
            lock (_lock)
            {
                _messages.Remove(message);
            }

            return;
        }

        MqttApplicationMessageReceivedEventArgs? link;
        lock (_lock)
        {
            message.Settled = true;
            link = message.Link;
            if (link is not null)
            {
                _messages.Remove(message);
            }
        }

        if (link is null)
        {
            // Acknowledged when the broker sends it again.
            return;
        }

        try
        {
            await link.AcknowledgeAsync(CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The link dropped just now: remembered as settled for the redelivery.
        catch (Exception)
#pragma warning restore CA1031
        {
            lock (_lock)
            {
                message.Link = null;
                _messages.Add(message);
            }
        }
    }

    private sealed class Message(MqttApplicationMessageReceivedEventArgs received)
    {
        private readonly ushort _packetId = received.PacketIdentifier;
        private readonly byte[] _payload = [.. received.ApplicationMessage.PayloadSegment];

        public string Topic { get; } = received.ApplicationMessage.Topic;

        /// <summary>The message as received on the current link; <see langword="null"/> once that link is gone.</summary>
        public MqttApplicationMessageReceivedEventArgs? Link { get; set; } = received;

        public bool Settled { get; set; }

        public bool Matches(MqttApplicationMessageReceivedEventArgs other) =>
            other.PacketIdentifier == _packetId && other.ApplicationMessage.Topic == Topic
            && other.ApplicationMessage.PayloadSegment.AsSpan().SequenceEqual(_payload);
    }
}
