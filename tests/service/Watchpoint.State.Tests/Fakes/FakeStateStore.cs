using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.State.Tests.Fakes;

/// <summary>An in-memory <see cref="IStateStore"/> that records every batch and can fail on demand.</summary>
internal sealed class FakeStateStore : IStateStore
{
    private readonly ConcurrentDictionary<(string Kind, Guid Key), StateItem> _items = new();
    private readonly ConcurrentDictionary<(string Consumer, int Partition), long> _checkpoints = new();

    /// <summary>Gets every batch written successfully, in order.</summary>
    public List<StateSnapshotBatch> Batches { get; } = [];

    /// <summary>Gets or sets the number of next writes that fail.</summary>
    public int FailNext { get; set; }

    /// <summary>Gets or sets a value indicating whether reads fail.</summary>
    public bool FailReads { get; set; }

    /// <summary>Gets or sets what happens once, just before the next write (another node meanwhile).</summary>
    public Func<Task>? BeforeWrite { get; set; }

    public IReadOnlyCollection<StateItem> Items => [.. _items.Values];

    private readonly ConcurrentDictionary<(string Consumer, int Partition), long> _streams = new();

    public Task<IReadOnlyDictionary<int, long>> ReadStreamsAsync(string consumer, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<int, long>>(_streams.Where(kv => kv.Key.Consumer == consumer).ToDictionary(kv => kv.Key.Partition, kv => kv.Value));

    public long? CheckpointOf(string consumer, int partition) => _checkpoints.TryGetValue((consumer, partition), out var value) ? value : null;

    public async Task<bool> WriteSnapshotAsync(StateSnapshotBatch batch, CancellationToken ct)
    {
        StateStoreRules.Validate(batch);
        if (FailNext > 0)
        {
            FailNext--;
            throw new InvalidOperationException("Simulated snapshot write failure.");
        }

        if (BeforeWrite is { } before)
        {
            BeforeWrite = null;
            await before();
        }

        lock (Batches)
        {
            var stored = _checkpoints.GetValueOrDefault((batch.Consumer, batch.Partition));
            var has = _streams.TryGetValue((batch.Consumer, batch.Partition), out var stream);
            var reset = batch.ResetFrom == stored && ((has ? stream : (long?)null) != batch.Stream || batch.ResetFrom > batch.CollectedAt);
            if (!reset && (stored > batch.CollectedAt || (has && batch.Stream is { } other && other != stream)))
            {
                return false;
            }

            foreach (var item in batch.Upserts)
            {
                _items[(item.Kind, item.Key)] = item;
            }

            foreach (var key in batch.Deletes)
            {
                _items.TryRemove((key.Kind, key.Key), out _);
            }

            _checkpoints[(batch.Consumer, batch.Partition)] = reset ? batch.Sequence : Math.Max(stored, batch.Sequence);
            if (batch.Stream is { } now)
            {
                _streams[(batch.Consumer, batch.Partition)] = now;
            }

            Batches.Add(batch);
        }

        return true;
    }

    public async IAsyncEnumerable<StateItem> ReadItemsAsync(string kind, IReadOnlyCollection<int> partitions, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        foreach (var item in _items.Values.Where(i => i.Kind == kind && partitions.Contains(i.Partition)).ToList())
        {
            yield return item;
        }
    }

    public Task<IReadOnlyDictionary<int, long>> ReadCheckpointsAsync(string consumer, CancellationToken ct) =>
        FailReads ? Task.FromException<IReadOnlyDictionary<int, long>>(new InvalidOperationException("Simulated read failure.")) :
        Task.FromResult<IReadOnlyDictionary<int, long>>(_checkpoints.Where(kv => kv.Key.Consumer == consumer).ToDictionary(kv => kv.Key.Partition, kv => kv.Value));
}
