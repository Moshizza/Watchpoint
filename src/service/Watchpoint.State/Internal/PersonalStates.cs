using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>
/// Clears personal data from the live state (spec STA §6.7) on the worker of the partition: what is older than the limit of the site, and on request what refers
/// to one person. It only writes records; the state changes when it gets them, like every node that follows.
/// </summary>
internal sealed class PersonalStates(StateStore store, PersonalData personal, ILogRecordTypeRegistry records, IPersonalDataLimit? limit = null) : IPartitionOperationHandler
{
    /// <summary>The name of the operation.</summary>
    public const string OperationName = "state.erasePerson";

    /// <summary>How often a partition is looked through for what is past the limit, like the purge of the history (spec HIS §12).</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly (DateTimeOffset Next, TimeSpan Limit)[] _looked = new (DateTimeOffset, TimeSpan)[Partitioning.PartitionCount];

    public string Name => OperationName;

    /// <summary>The records that clear what is past the limit; none before the next look is due.</summary>
    public IReadOnlyList<LogEnvelope> Due(int partition, DateTimeOffset now)
    {
        if (limit?.Limit is not { } kept || (now < _looked[partition].Next && _looked[partition].Limit == kept))
        {
            return [];
        }

        _looked[partition] = (now + Interval, kept);
        var upTo = now - kept;
        return Clearing(partition, now, upTo, (_, property) => (property.SourceTime ?? property.ReceivedTime) <= upTo);
    }

    /// <summary>The records that clear what refers to a person. Values of before now do not bring it back.</summary>
    public IReadOnlyList<LogEnvelope> OfPerson(int partition, DateTimeOffset now, string person) =>
        Clearing(partition, now, now, (path, property) => PersonalData.RefersTo(path, property.Value!.Value, person));

    public PartitionOperationAnswer? Run(PartitionContext context, PartitionOperation operation)
    {
        // A repeat finds only what is left.
        var cleared = OfPerson(context.Partition, context.Now, Encoding.UTF8.GetString(operation.Request.Span));
        foreach (var record in cleared)
        {
            context.Emit(record);
        }

        return new PartitionOperationAnswer(Encoding.UTF8.GetBytes(cleared.Count.ToString(CultureInfo.InvariantCulture)), MustBeKept: true);
    }

    private List<LogEnvelope> Clearing(int partition, DateTimeOffset now, DateTimeOffset upTo, Func<PropertyPath, PropertyState, bool> isDue)
    {
        var result = new List<LogEnvelope>();
        foreach (var state in store.OfPartition(partition))
        {
            foreach (var (path, property) in state.Properties)
            {
                if (property.Value is not { IsNull: false } value || !isDue(path, property))
                {
                    continue;
                }

                var left = personal.Clear(state.Type, path, value);
                if (left.Equals(value))
                {
                    continue;
                }

                // A source clock may run ahead: the value itself is always among what is cleared.
                var last = property.SourceTime is { } source && source > upTo ? source : upTo;
                result.Add(new LogEnvelope(
                    Guid.CreateVersion7(now), RecordKinds.PropertyCleared, now, null, partition,
                    state.Kind == EntityKind.Device ? DeviceId.From(state.EntityId) : null, state.Kind == EntityKind.Server ? ServerId.From(state.EntityId) : null,
                    RecordOrigin.System, RecordCorrelation.None, records.SerializeBody(RecordKinds.PropertyCleared, new PropertyClearedBody(path.Value, last, left))));
            }
        }

        return result;
    }
}

/// <summary>Asks every partition to clear what refers to a person.</summary>
internal sealed class StatePrivacy(IPartitionOperations operations) : IStatePrivacy
{
    public async Task<int> EraseSubjectAsync(string person, CancellationToken ct)
    {
        var request = Encoding.UTF8.GetBytes(person);
        var answers = await Task.WhenAll(Enumerable.Range(0, Partitioning.PartitionCount)
            .Select(p => operations.InvokeAsync(p, PersonalStates.OperationName, Guid.CreateVersion7(), request, ct))).ConfigureAwait(false);
        return answers.Sum(a => Utf8Parser.TryParse(a.Body.Span, out int count, out _) ? count : 0);
    }
}
