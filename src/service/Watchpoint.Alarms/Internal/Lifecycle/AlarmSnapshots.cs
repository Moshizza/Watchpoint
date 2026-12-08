using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>
/// The open alarms as snapshot items (spec ALM §9, STA §8.1: consumer <c>alarms</c>, kind <c>alarm</c>, one item per open alarm with the whole
/// <see cref="Alarm"/> as JSON). Closed alarms are deleted from the snapshot. At recovery the alarms are restored before the replay, which then
/// re-applies the <c>alarm.*</c> records after the checkpoint idempotently.
/// </summary>
/// <param name="runtime">The alarms.</param>
/// <param name="evaluators">The evaluators (they hold the processed sequence).</param>
internal sealed class AlarmSnapshot(AlarmRuntime runtime, AlarmEvaluators evaluators) : ISnapshotParticipant
{
    /// <summary>The checkpoint consumer.</summary>
    public const string ConsumerName = "alarms";

    /// <summary>The item kind.</summary>
    public const string ItemKind = "alarm";

    /// <inheritdoc />
    public string Consumer => ConsumerName;

    /// <inheritdoc />
    public string Kind => ItemKind;

    /// <inheritdoc />
    public SnapshotContribution Collect(int partition)
    {
        var (upserts, deletes) = runtime.Partition(partition).TakeChanges();
        var sequence = evaluators.Sequence(partition);
        return new SnapshotContribution(
            [.. upserts.Select(a => new StateItem(ItemKind, a.Id.Value, partition, JsonSerializer.SerializeToUtf8Bytes(a, AlarmJson.Info<Alarm>()), sequence))],
            [.. deletes.Select(id => new StateItemKey(ItemKind, id.Value))]);
    }

    /// <inheritdoc />
    public void Restore(int partition, IReadOnlyList<StateItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var lifecycle = runtime.Partition(partition);
        foreach (var item in items.Where(i => i.Kind == ItemKind && i.Partition == partition))
        {
            lifecycle.Load(JsonSerializer.Deserialize(item.PayloadJson.Span, AlarmJson.Info<Alarm>()) ?? throw new JsonException($"Snapshot item {item.Key} is empty."));
        }

        lifecycle.TakeChanges();
    }

    /// <inheritdoc />
    public void RestoreCheckpoint(int partition, long checkpoint) => evaluators.Advance(partition, checkpoint);
}

/// <summary>
/// The evaluation state of a partition as one snapshot item (spec ALM §9: consumer <c>alarms</c>, kind <c>alarm-eval</c>): delay timers, count
/// windows, sequence progress and open event alarms. Written only when it changed.
/// </summary>
/// <param name="evaluators">The evaluators.</param>
internal sealed class AlarmEvaluationSnapshot(AlarmEvaluators evaluators) : ISnapshotParticipant
{
    /// <summary>The item kind.</summary>
    public const string ItemKind = "alarm-eval";

    private readonly Dictionary<int, byte[]> _last = [];

    /// <inheritdoc />
    public string Consumer => AlarmSnapshot.ConsumerName;

    /// <inheritdoc />
    public string Kind => ItemKind;

    /// <summary>The key of the item of a partition.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The key.</returns>
    public static Guid KeyOf(int partition) => new(partition, 0, 0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA8);

    /// <inheritdoc />
    public SnapshotContribution Collect(int partition)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(evaluators.For(partition).Export(), AlarmJson.Info<EvaluationSnapshot>());
        if (_last.TryGetValue(partition, out var last) && last.AsSpan().SequenceEqual(bytes))
        {
            return new SnapshotContribution([], []);
        }

        _last[partition] = bytes;
        return new SnapshotContribution([new StateItem(ItemKind, KeyOf(partition), partition, bytes, evaluators.Sequence(partition))], []);
    }

    /// <inheritdoc />
    public void Restore(int partition, IReadOnlyList<StateItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.FirstOrDefault(i => i.Kind == ItemKind && i.Partition == partition) is { } item)
        {
            evaluators.For(partition).Import(JsonSerializer.Deserialize(item.PayloadJson.Span, AlarmJson.Info<EvaluationSnapshot>()) ?? throw new JsonException("Empty evaluation snapshot."));
            _last[partition] = item.PayloadJson.ToArray();
        }
    }

    /// <inheritdoc />
    public void RestoreCheckpoint(int partition, long checkpoint) => evaluators.Advance(partition, checkpoint);
}
