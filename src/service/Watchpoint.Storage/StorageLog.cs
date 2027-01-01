using Microsoft.Extensions.Logging;

namespace Watchpoint.Storage;

/// <summary>Log events of the storage module (spec STO §10, event ids 1200–1299).</summary>
internal static partial class StorageLog
{
    [LoggerMessage(EventId = 1201, Level = LogLevel.Information, Message = "Database {Key} ({Provider} {Version}) reachable")]
    public static partial void DatabaseReachable(ILogger logger, string key, string provider, string version);

    [LoggerMessage(EventId = 1202, Level = LogLevel.Warning, Message = "Database {Key} unreachable, retrying in {DelayMs} ms ({Target}: {Reason})")]
    public static partial void DatabaseUnreachable(ILogger logger, string key, long delayMs, string target, string reason);

    [LoggerMessage(EventId = 1203, Level = LogLevel.Warning, Message = "TimescaleDB extension not available on {Key}; history uses plain partitioning")]
    public static partial void TimescaleMissing(ILogger logger, string key);

    [LoggerMessage(EventId = 1204, Level = LogLevel.Warning, Message = "Storage settings: {Warning}")]
    public static partial void SettingsWarning(ILogger logger, string warning);

    [LoggerMessage(EventId = 1210, Level = LogLevel.Information, Message = "Applied migration {Migration} for module {Module}")]
    public static partial void MigrationApplied(ILogger logger, string migration, string module);

    [LoggerMessage(EventId = 1211, Level = LogLevel.Error, Message = "Migration {Migration} for module {Module} failed")]
    public static partial void MigrationFailed(ILogger logger, Exception exception, string migration, string module);

    [LoggerMessage(EventId = 1220, Level = LogLevel.Debug,
        Message = "State snapshot written: consumer {Consumer}, partition {Partition}, {Upserts} upserts, {Deletes} deletes, sequence {Sequence}")]
    public static partial void SnapshotWritten(ILogger logger, string consumer, int partition, int upserts, int deletes, long sequence);

    [LoggerMessage(EventId = 1212, Level = LogLevel.Information, Message = "Waiting for the migration lock of database {Key}")]
    public static partial void MigrationLockWaiting(ILogger logger, string key);

    [LoggerMessage(EventId = 1221, Level = LogLevel.Warning, Message = "The revisions of the configuration could not be read: what other nodes change is not known until they can be")]
    public static partial void RevisionsUnread(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1222, Level = LogLevel.Warning, Message = "The configuration of {Part} changed on another node and could not be read; its last state stays in force and it is read again")]
    public static partial void PartUnread(ILogger logger, Exception exception, string part);

    [LoggerMessage(EventId = 1223, Level = LogLevel.Error, Message = "The configuration of {Part} has not been compared with the other nodes for more than {Seconds} s: it may be out of date")]
    public static partial void PartBehind(ILogger logger, string part, double seconds);

    [LoggerMessage(EventId = 1224, Level = LogLevel.Information, Message = "The configuration of {Part} is up to date again")]
    public static partial void PartCurrent(ILogger logger, string part);

    [LoggerMessage(EventId = 1225, Level = LogLevel.Information, Message = "A direct write of {Part}, attempt {Attempt}: another node wrote it since the check")]
    public static partial void WriteAgain(ILogger logger, string part, int attempt);

    [LoggerMessage(EventId = 1226, Level = LogLevel.Warning, Message = "Nothing written in {Part}: another node changed it and that could not be read")]
    public static partial void WriteRefused(ILogger logger, Exception exception, string part);

    [LoggerMessage(EventId = 1232, Level = LogLevel.Warning, Message = "Nothing written in {Part}: the database ended the write because of another one")]
    public static partial void WriteCollided(ILogger logger, Exception exception, string part);

    [LoggerMessage(EventId = 1227, Level = LogLevel.Critical,
        Message = "This is Watchpoint {Program}, but the database was migrated by Watchpoint {Database}, which it does not understand. This program changed nothing. Install Watchpoint {Database} here, or restore a backup made with {Program}")]
    public static partial void ProgramTooOld(ILogger logger, Version program, Version database);

    [LoggerMessage(EventId = 1228, Level = LogLevel.Critical,
        Message = "This is Watchpoint {Program}, and these nodes still run on a version that is too old to work with its database: {Nodes}. Nothing was changed. Update them one minor version after the other, or stop them, then start this node again")]
    public static partial void NodesTooOld(ILogger logger, Version program, string nodes);

    [LoggerMessage(EventId = 1229, Level = LogLevel.Warning, Message = "The other nodes could not be told in the database whether this program runs: {Reason}")]
    public static partial void VersionNotSaid(ILogger logger, string reason);

    [LoggerMessage(EventId = 1230, Level = LogLevel.Critical,
        Message = "The database is being updated to Watchpoint {Database}, and that update has not finished: this program misses {Missing}. Nothing was changed. Start a node with Watchpoint {Database} first, then this one")]
    public static partial void DatabaseIncomplete(ILogger logger, Version database, string missing);

    [LoggerMessage(EventId = 1231, Level = LogLevel.Information,
        Message = "The database is of the newer version {Database}: this program ({Program}) uses its tables as they are and changes none of them")]
    public static partial void DatabaseNewer(ILogger logger, Version database, Version program);
}
