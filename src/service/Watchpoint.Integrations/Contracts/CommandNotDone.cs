namespace Watchpoint.Integrations.Contracts;

/// <summary>
/// What the runtime, not the connector, says of a command it could not finish (spec IRT §9): the keys of the messages. Whoever
/// asked has to know whether the command can have reached the system.
/// </summary>
public static class CommandNotDone
{
    /// <summary>With the category <c>InvalidState</c>: the connection does not have the device, or not yet. The command was not given to the connector.</summary>
    public const string NotImported = "deviceNotImported";

    /// <summary>With the category <c>ConnectionDown</c>, as below. It was given to the connector, which then stopped: nobody knows whether it reached the system.</summary>
    public const string Interrupted = "commandInterrupted";

    /// <summary>This node does not run the connection any more, or it stops: the command was not given to the connector.</summary>
    public const string NotGiven = "cluster.fence.stale_token";
}
