namespace Watchpoint.Pipeline.Internal.Nats;

/// <summary>The sizes streams can have together when there is less room than they ask for (spec PIP §5.1).</summary>
internal static class StreamSizes
{
    /// <summary>
    /// What to try, the largest first. All have the same limit, which goes down by a quarter and a third in turn (so by half in two steps): the
    /// largest stream gives way first, and a small one keeps what it asks for until the limit reaches it.
    /// </summary>
    /// <param name="wanted">What each stream asks for.</param>
    /// <param name="smallest">The smallest size of a stream, unless it asks for less.</param>
    /// <returns>The sizes, in the order of <paramref name="wanted"/>.</returns>
    public static IEnumerable<IReadOnlyList<long>> Plans(IReadOnlyList<long> wanted, long smallest)
    {
        var largest = wanted.Max();
        for (var half = largest; ; half /= 2)
        {
            foreach (var limit in new[] { half, half / 4 * 3 })
            {
                yield return [.. wanted.Select(w => Math.Min(w, Math.Max(limit, smallest)))];
                if (limit <= smallest)
                {
                    yield break;
                }
            }
        }
    }
}
