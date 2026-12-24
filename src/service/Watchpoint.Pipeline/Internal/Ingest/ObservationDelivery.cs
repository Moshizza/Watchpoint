using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Internal.Partitions;

namespace Watchpoint.Pipeline.Internal.Ingest;

/// <summary>What became of one observation of a delivery (spec PIP §8.1).</summary>
internal enum DeliveryOutcome
{
    /// <summary>Not taken: to send again, with the same id.</summary>
    Again,

    /// <summary>In the log.</summary>
    Accepted,

    /// <summary>Nothing changed.</summary>
    Unchanged,

    /// <summary>Refused for good, with an error.</summary>
    Rejected,
}

/// <summary>The outcomes of a delivery, in the order of its observations.</summary>
/// <param name="Outcomes">One outcome per observation.</param>
/// <param name="Errors">The errors of the rejected ones, by index.</param>
/// <param name="Sequence">The last sequence of the log known to the partition's worker.</param>
internal sealed record DeliveryResult(DeliveryOutcome[] Outcomes, IReadOnlyDictionary<int, Error> Errors, long Sequence);

/// <summary>
/// One attempt to have a partition worker process observations of a connection, in a cluster (spec PIP §8.1): collects an outcome
/// per observation. When one is not taken because the partition or the log is not available, those after it are not taken either.
/// </summary>
internal sealed class ObservationDelivery(int count) : IIngestReceiver
{
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly DeliveryOutcome[] _outcomes = new DeliveryOutcome[count];
    private readonly Dictionary<int, Error> _errors = [];
    private int _pending = count;
    private volatile bool _broken;

    public long? StartedTimestamp => null;

    public bool IsBroken => _broken;

    /// <summary>Completes when every observation has its outcome.</summary>
    public Task Completion => _done.Task;

    public void Complete(IngestItem item, IngestOutcome outcome) =>
        Set(item.Index, outcome == IngestOutcome.Accepted ? DeliveryOutcome.Accepted : DeliveryOutcome.Unchanged, null);

    public void Reject(IngestItem item, Error error)
    {
        var again = PartitionWorker.StopsPartition(error);
        _broken |= again;
        Set(item.Index, again ? DeliveryOutcome.Again : DeliveryOutcome.Rejected, again ? null : error);
    }

    /// <summary>The outcomes so far; an observation without one is to send again, and what comes for it later is ignored.</summary>
    public DeliveryResult Close(long sequence)
    {
        lock (_gate)
        {
            _broken = true;
            _pending = 0;
            return new DeliveryResult(_outcomes, _errors, sequence);
        }
    }

    private void Set(int index, DeliveryOutcome outcome, Error? error)
    {
        lock (_gate)
        {
            if (_pending == 0)
            {
                return;
            }

            _outcomes[index] = outcome;
            if (error is not null)
            {
                _errors[index] = error;
            }

            if (--_pending == 0)
            {
                _done.TrySetResult();
            }
        }
    }
}
