namespace Watchpoint.Pipeline.Contracts;

/// <summary>
/// The servers of an event log that grows with its cluster (spec CLU §4.4): the copies of a stream follow their number up to the setting.
/// </summary>
public interface IEventLogServers
{
    /// <summary>Counts the servers that can hold a copy.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>
    /// The servers; 1 when it is not known now, which raises nothing; <see langword="null"/> where somebody else sees to them (External, routes written by
    /// hand): there the setting is the number of copies.
    /// </returns>
    ValueTask<int?> CountAsync(CancellationToken ct);
}

/// <summary>How many copies of a stream there should be (spec CLU §4.4).</summary>
public static class EventLogCopies
{
    /// <summary>The copies of a cluster that nobody set another number for.</summary>
    public const int Default = 3;

    /// <summary>
    /// One, three or five: as many as there are servers for, up to the setting. Two copies need both servers and protect against nothing. A server that left
    /// never lowers the number; a smaller setting does.
    /// </summary>
    /// <param name="wanted">The setting; <see langword="null"/> when nobody set one: <see cref="Default"/>, and nothing is lowered.</param>
    /// <param name="servers">The servers.</param>
    /// <param name="existing">The copies the stream has; 0 for a new one.</param>
    /// <returns>The copies.</returns>
    public static int For(int? wanted, int servers, int existing) =>
        wanted <= existing ? wanted.Value : Math.Max(existing, Math.Min(wanted ?? Default, servers >= 5 ? 5 : servers >= 3 ? 3 : 1));
}
