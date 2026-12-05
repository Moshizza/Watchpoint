namespace Watchpoint.Api.Contracts.Live;

/// <summary>Helpers for topics sending snapshots.</summary>
public static class LiveSinkExtensions
{
    /// <summary>The default number of items per snapshot chunk.</summary>
    public const int DefaultChunkSize = 500;

    /// <summary>Sends a whole snapshot in chunks of <paramref name="chunkSize"/> items (one empty chunk when there is no item).</summary>
    /// <param name="sink">The sink.</param>
    /// <param name="sequence">The sequence the snapshot is at.</param>
    /// <param name="items">The items.</param>
    /// <param name="chunkSize">The items per chunk.</param>
    public static void SendSnapshot(this ILiveSink sink, long sequence, IReadOnlyList<object> items, int chunkSize = DefaultChunkSize)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);
        if (items.Count == 0)
        {
            sink.Snapshot(sequence, [], last: true);
            return;
        }

        for (var offset = 0; offset < items.Count; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, items.Count - offset);
            sink.Snapshot(sequence, [.. items.Skip(offset).Take(count)], last: offset + count >= items.Count);
        }
    }
}
