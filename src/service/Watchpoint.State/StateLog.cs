using Microsoft.Extensions.Logging;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.State;

/// <summary>Log events of the state module (spec STA §11, event ids 1700–1799).</summary>
internal static partial class StateLog
{
    [LoggerMessage(EventId = 1701, Level = LogLevel.Information, Message = "State recovered: {Entities} entities from snapshot, {Replayed} records replayed in {DurationMs} ms")]
    public static partial void StateRecovered(ILogger logger, int entities, long replayed, long durationMs);

    [LoggerMessage(EventId = 1710, Level = LogLevel.Debug, Message = "Snapshot partition {Partition}: {Count} entities at sequence {Sequence}")]
    public static partial void SnapshotWritten(ILogger logger, int partition, int count, long sequence);

    [LoggerMessage(EventId = 1720, Level = LogLevel.Warning, Message = "Snapshot write failed for partition {Partition}; will retry")]
    public static partial void SnapshotWriteFailed(ILogger logger, int partition, Exception exception);

    [LoggerMessage(EventId = 1721, Level = LogLevel.Information, Message = "Snapshot of partition {Partition} at sequence {Sequence} not written: another node wrote a newer one")]
    public static partial void SnapshotOutdated(ILogger logger, int partition, long sequence);

    [LoggerMessage(EventId = 1722, Level = LogLevel.Information, Message = "Loaded the stored snapshots of {Partitions} gained partitions in {DurationMs} ms")]
    public static partial void GainedLoaded(ILogger logger, int partitions, long durationMs);

    [LoggerMessage(EventId = 1725, Level = LogLevel.Error, Message = "The event log was lost or restored from a backup: stored positions are not in it, records may be missing. Gone on from: {Positions}")]
    public static partial void LogLostOrRestored(ILogger logger, string positions);

    [LoggerMessage(EventId = 1726, Level = LogLevel.Warning, Message = "The end of {Stream} cannot be read: the stored positions are not checked against it")]
    public static partial void StreamEndUnknown(ILogger logger, LogStream stream, Exception exception);

    [LoggerMessage(EventId = 1727, Level = LogLevel.Warning, Message = "The journal entry about records missing from {Stream} could not be written")]
    public static partial void LostRecordsNotReported(ILogger logger, string stream, Exception exception);

    [LoggerMessage(EventId = 1724, Level = LogLevel.Warning, Message = "Stored snapshots of gained partitions end before the records the log still has. Kept from memory: {Kept}. Records lost to both, the newer state taken: {Lost}")]
    public static partial void GainedBehindTheLog(ILogger logger, string kept, string lost);

    [LoggerMessage(EventId = 1723, Level = LogLevel.Warning, Message = "The stored snapshots of {Partitions} gained partitions cannot be read: they go on from the state this node has, with a longer replay")]
    public static partial void GainedNotLoaded(ILogger logger, int partitions, Exception exception);

    [LoggerMessage(EventId = 1728, Level = LogLevel.Debug, Message = "The other nodes were not told what is stale in partition {Partition}; the next message says it again")]
    public static partial void NotShared(ILogger logger, int partition, Exception exception);

    [LoggerMessage(EventId = 1729, Level = LogLevel.Debug, Message = "What the owner of partition {Partition} told was not applied; the next message says it again")]
    public static partial void SharedNotApplied(ILogger logger, int partition, Exception exception);

    [LoggerMessage(EventId = 1730, Level = LogLevel.Error, Message = "Aggregate drift detected for a scope: {Details}; corrected")]
    public static partial void AggregateDriftCorrected(ILogger logger, string details);

    [LoggerMessage(EventId = 1731, Level = LogLevel.Debug, Message = "Aggregate check skipped partition {Partition}")]
    public static partial void AggregateCheckSkipped(ILogger logger, int partition, Exception exception);

    [LoggerMessage(EventId = 1750, Level = LogLevel.Warning, Message = "The counts of a live subscription cannot be read; nothing is sent until they can")]
    public static partial void LiveCountFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1740, Level = LogLevel.Warning, Message = "Listener {Listener} overflowed")]
    public static partial void ListenerOverflowed(ILogger logger, string listener);
}
