using NATS.Client.Core;

namespace Watchpoint.Pipeline.Contracts;

/// <summary>
/// The NATS connection options of the event log endpoint (spec PIP §13: token, TLS unless loopback, reconnect without limit),
/// for modules that open a connection of their own to the same servers (the cluster's lease and membership buckets, CLU §4).
/// </summary>
public interface IEventLogConnectionOptions
{
    /// <summary>Returns the options of a new connection.</summary>
    /// <param name="clientName">The client name shown by the server.</param>
    /// <returns>The options.</returns>
    NatsOpts Create(string clientName);
}
