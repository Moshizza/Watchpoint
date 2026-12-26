namespace Watchpoint.History.Contracts;

/// <summary>
/// The durable consumers that write the events into the history (spec HIS §5). What one of them has acknowledged is stored: their positions in the statistics of the
/// event log say up to where the history goes.
/// </summary>
public static class HistoryConsumers
{
    /// <summary>The events, system events and notes of the partitions.</summary>
    public const string Events = "his-events";

    /// <summary>The system events and notes of the system stream.</summary>
    public const string SystemEvents = "his-events-sys";
}
