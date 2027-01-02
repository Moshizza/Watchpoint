using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Ingest;

/// <summary>A validated, normalised observation on its way to a partition worker (spec PIP §7).</summary>
internal sealed class IngestItem
{
    public required Guid Id { get; init; }

    public required ObservationKind Kind { get; init; }

    public DeviceId? Device { get; init; }

    public ServerId? Server { get; init; }

    /// <summary>The id of the device or server.</summary>
    public required Guid Target { get; init; }

    public required int Partition { get; init; }

    public PropertyPath Property { get; init; }

    /// <summary>The value; the partition worker takes out what may not come in (spec PIP §7.2).</summary>
    public WpValue Value { get; set; }

    public Quality Quality { get; init; }

    public EventPath Event { get; init; }

    public IReadOnlyDictionary<string, WpValue>? Payload { get; init; }

    public Severity Severity { get; init; }

    public HealthRecordBody? Health { get; init; }

    public required DateTimeOffset ReceivedTime { get; init; }

    /// <summary>The source time, already replaced by the received time when it was too far in the future.</summary>
    public DateTimeOffset? SourceTime { get; init; }

    /// <summary>The source time that was replaced, if any (clock drift hint).</summary>
    public DateTimeOffset? DriftedSourceTime { get; init; }

    public required ConnectionId Connection { get; init; }

    public CommandId? Command { get; init; }

    /// <summary>Gets the script that reports it, for a device of its own.</summary>
    public ScriptCause? Script { get; init; }

    /// <summary>Gets whether the event is a late replay from a remote host's buffer (<see cref="Contracts.Observation.Replayed"/>).</summary>
    public bool Replayed { get; init; }

    /// <summary>Who waits for the outcome of this observation.</summary>
    public required IIngestReceiver Call { get; init; }

    /// <summary>The place of the observation in its <see cref="ObservationDelivery"/> (cluster only).</summary>
    public int Index { get; init; }

    /// <summary>The lease token under which this node ran the connection when it took the observation (cluster only).</summary>
    public ulong? Token { get; set; }

    /// <summary>Whether the outcome was reported to <see cref="Call"/>; an observation reports exactly once.</summary>
    public bool Settled { get; private set; }

    public void Settle(IngestOutcome outcome)
    {
        if (!Settled)
        {
            Settled = true;
            Call.Complete(this, outcome);
        }
    }

    public void Reject(Error error)
    {
        if (!Settled)
        {
            Settled = true;
            Call.Reject(this, error);
        }
    }

    /// <summary>The same observation for one attempt of a delivery, which gets its outcome.</summary>
    public IngestItem For(IIngestReceiver receiver, int index) => new()
    {
        Id = Id,
        Kind = Kind,
        Device = Device,
        Server = Server,
        Target = Target,
        Partition = Partition,
        Property = Property,
        Value = Value,
        Quality = Quality,
        Event = Event,
        Payload = Payload,
        Severity = Severity,
        Health = Health,
        ReceivedTime = ReceivedTime,
        SourceTime = SourceTime,
        DriftedSourceTime = DriftedSourceTime,
        Connection = Connection,
        Command = Command,
        Script = Script,
        Replayed = Replayed,
        Call = receiver,
        Index = index,
    };
}

/// <summary>Gets the outcome of observations: the ingest call, or one attempt of a delivery in a cluster.</summary>
internal interface IIngestReceiver
{
    /// <summary>When the call started, or <see langword="null"/> when the partition worker does not measure the latency.</summary>
    long? StartedTimestamp { get; }

    /// <summary>
    /// Whether an earlier observation of the same delivery was not taken: the ones after it are not processed, so that they keep
    /// their order when they are sent again.
    /// </summary>
    bool IsBroken { get; }

    void Complete(IngestItem item, IngestOutcome outcome);

    void Reject(IngestItem item, Error error);
}

/// <summary>What happened to an observation.</summary>
internal enum IngestOutcome
{
    Accepted,
    Unchanged,
    Coalesced,
    Rejected,
    Disabled,
}

/// <summary>
/// One <c>IngestAsync</c> call: counts the outcome of its observations and completes when the last one is known. Every
/// observation reports exactly once, from any thread.
/// </summary>
internal sealed class IngestCall : IIngestReceiver
{
    private readonly TaskCompletionSource<IngestResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly PipelineMetrics _metrics;
    private readonly string _connection;
    private List<RejectedObservation>? _rejected;
    private int _pending;
    private int _accepted;
    private int _unchanged;
    private int _coalesced;

    public IngestCall(int observations, long startedTimestamp, PipelineMetrics metrics, ConnectionId connection)
    {
        // One more than the observations: released by Seal, so that the call cannot complete while it is still routed.
        _pending = observations + 1;
        StartedTimestamp = startedTimestamp;
        _metrics = metrics;
        _connection = connection.ToString();
    }

    public long StartedTimestamp { get; }

    public Task<IngestResult> Completion => _done.Task;

    long? IIngestReceiver.StartedTimestamp => StartedTimestamp;

    bool IIngestReceiver.IsBroken => false;

    void IIngestReceiver.Complete(IngestItem item, IngestOutcome outcome) => Complete(outcome);

    void IIngestReceiver.Reject(IngestItem item, Error error) => Reject(item.Id, error);

    public void Complete(IngestOutcome outcome)
    {
        switch (outcome)
        {
            case IngestOutcome.Accepted:
                Interlocked.Increment(ref _accepted);
                break;
            case IngestOutcome.Unchanged:
                Interlocked.Increment(ref _unchanged);
                break;
            case IngestOutcome.Coalesced:
                Interlocked.Increment(ref _coalesced);
                break;
        }

        _metrics.Observation(_connection, outcome);
        Release();
    }

    public void Reject(Guid observationId, Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        lock (_done)
        {
            (_rejected ??= []).Add(new RejectedObservation(observationId, error));
        }

        _metrics.Observation(_connection, IngestOutcome.Rejected, error.Code.Value);
        Release();
    }

    public void Seal() => Release();

    private void Release()
    {
        if (Interlocked.Decrement(ref _pending) != 0)
        {
            return;
        }

        IReadOnlyList<RejectedObservation> rejected;
        lock (_done)
        {
            rejected = _rejected is null ? [] : _rejected;
        }

        _done.TrySetResult(new IngestResult(_accepted, _unchanged, _coalesced, rejected));
    }
}
