namespace Watchpoint.Cluster.Contracts;

/// <summary>A stream of the event log, or a durable consumer of one, and the servers that have a complete copy of it (spec CLU §4.4).</summary>
/// <param name="Name">Its name.</param>
/// <param name="Wanted">The copies it has by its configuration.</param>
/// <param name="Complete">The servers whose copy is complete now.</param>
public sealed record LogCopy(string Name, int Wanted, IReadOnlyList<string> Complete);

/// <summary>Where the copies of the event log are, as last read (spec CLU §4.4).</summary>
/// <param name="Servers">
/// The servers that form the majority; 0 when the event log is not on the nodes (<c>Nats:Mode</c> External); <see langword="null"/> when nobody here knows
/// them (routes written by hand).
/// </param>
/// <param name="Answering">The names of those that answer.</param>
/// <param name="NodeServers">The server of each known node.</param>
/// <param name="Copies">The streams and their durable consumers, without the files on their way between the nodes.</param>
public sealed record LogCopies(int? Servers, IReadOnlyCollection<string> Answering, IReadOnlyDictionary<Guid, string> NodeServers, IReadOnlyList<LogCopy> Copies)
{
    /// <summary>Gets the fewest complete copies anything has, or <see langword="null"/> when there is nothing.</summary>
    public int? Fewest => Copies.Count == 0 ? null : Copies.Min(c => c.Complete.Count);
}

/// <summary>
/// The copies of the event log, read in the background (spec CLU §4.4): health, the API and the pages take them from here, so that they cannot
/// contradict each other and nobody who reads them asks the event log.
/// </summary>
public interface IEventLogCopies
{
    /// <summary>Gets what was last read, or <see langword="null"/> when the copies cannot be counted or the last count is too old.</summary>
    LogCopies? Latest { get; }
}

/// <summary>Whether a node may be stopped now without stopping the event log (spec CLU §10). A warning: nothing is refused.</summary>
/// <param name="Safe">Whether it may.</param>
/// <param name="Reason">Why not yet: one of the constants of this record; <see langword="null"/> when it may.</param>
public sealed record NodeStop(bool Safe, string? Reason)
{
    /// <summary>The copies cannot be counted now.</summary>
    public const string Unknown = "unknown";

    /// <summary>The event log has one server, this node's.</summary>
    public const string OneServer = "oneServer";

    /// <summary>
    /// The event log has two servers, and this node's has what the other lacks: the event log stops when it is stopped. Two servers never become safe.
    /// </summary>
    public const string TwoServersStops = "twoServersStops";

    /// <summary>
    /// The event log has two servers, and the other one has what it lacks: it goes on writing, but without a majority. So the system works only in part
    /// while this node is stopped, commands may be refused even after a drain, nothing is recorded when the node is stopped with work on it, and the other
    /// node does not start again until this one is back (CLU §10, #886). Two servers never become safe.
    /// </summary>
    public const string TwoServersDegraded = "twoServersDegraded";

    /// <summary>Without this node's server the others are no majority, because one of them does not answer.</summary>
    public const string NoMajority = "noMajority";

    /// <summary>A stream or a durable consumer has not enough complete copies on the other servers yet.</summary>
    public const string CopiesIncomplete = "copiesIncomplete";

    /// <summary>Answers for one node.</summary>
    /// <param name="copies">The copies as last read; <see langword="null"/> when they cannot be counted.</param>
    /// <param name="node">The node.</param>
    /// <returns>The answer.</returns>
    public static NodeStop Of(LogCopies? copies, Guid node)
    {
        if (copies?.Servers is not { } servers)
        {
            return NotYet(Unknown);
        }

        if (servers == 0)
        {
            return new(true, null);
        }

        // Without a list of the known nodes, a server has the id of its node unless Nats:ServerName says otherwise.
        if (!copies.NodeServers.TryGetValue(node, out var server))
        {
            server = node.ToString();
            if (!copies.Answering.Contains(server))
            {
                return NotYet(Unknown);
            }
        }

        var keeps = copies.Copies.All(c => c.Complete.Count(s => s != server) >= Majority(c.Wanted));
        if (servers == 2)
        {
            return NotYet(keeps ? TwoServersDegraded : TwoServersStops);
        }

        if (servers == 1)
        {
            return copies.Answering.Contains(server) ? NotYet(OneServer) : new(true, null);
        }

        if (copies.Answering.Count(s => s != server) < Majority(servers))
        {
            return NotYet(NoMajority);
        }

        return keeps ? new(true, null) : NotYet(CopiesIncomplete);
    }

    private static int Majority(int of) => (of / 2) + 1;

    private static NodeStop NotYet(string reason) => new(false, reason);
}
