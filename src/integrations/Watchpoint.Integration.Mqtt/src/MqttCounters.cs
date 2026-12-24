using System.Collections.Concurrent;

namespace Watchpoint.Integration.Mqtt;

/// <summary>What the connector counted since it was initialized (diagnostics <c>stats</c>, spec C-MQTT §8).</summary>
internal sealed class MqttCounters
{
    private const int MaxErrorLength = 4096;

    private long _received;
    private long _decodeErrors;
    private long _coalesced;
    private long _dropped;
    private long _devicesCreated;
    private long _oversized;
    private long _queueDropped;
    private volatile string? _lastError;

    public long Received => Interlocked.Read(ref _received);

    public long DecodeErrors => Interlocked.Read(ref _decodeErrors);

    public long Coalesced => Interlocked.Read(ref _coalesced);

    public long Dropped => Interlocked.Read(ref _dropped);

    public long DevicesCreated => Interlocked.Read(ref _devicesCreated);

    public long Oversized => Interlocked.Read(ref _oversized);

    public long QueueDropped => Interlocked.Read(ref _queueDropped);

    public string? LastError => _lastError;

    /// <summary>Messages and decode errors per rule id (a connection has at most 2,000 rules).</summary>
    public ConcurrentDictionary<string, (long Messages, long DecodeErrors)> Rules { get; } = new(StringComparer.Ordinal);

    public void Message() => Interlocked.Increment(ref _received);

    public void Matched(string ruleId) => Rules.AddOrUpdate(ruleId, (1, 0), static (_, c) => (c.Messages + 1, c.DecodeErrors));

    public void DecodeFailed(string ruleId, string error)
    {
        Interlocked.Increment(ref _decodeErrors);
        Rules.AddOrUpdate(ruleId, (0, 1), static (_, c) => (c.Messages, c.DecodeErrors + 1));
        var text = ruleId + ": " + error;
        _lastError = text.Length > MaxErrorLength ? text[..MaxErrorLength] : text;
    }

    public void Coalesce() => Interlocked.Increment(ref _coalesced);

    public void Drop() => Interlocked.Increment(ref _dropped);

    public void TooLarge() => Interlocked.Increment(ref _oversized);

    public void DroppedFromQueue() => Interlocked.Increment(ref _queueDropped);

    public void DeviceCreated() => Interlocked.Increment(ref _devicesCreated);
}
