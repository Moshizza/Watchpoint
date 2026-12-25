namespace Watchpoint.Storage.Contracts;

/// <summary>
/// Whether a node has an archive (spec HIS §11). While any node has one, no node drops rows of the archived tables: the settings of the
/// nodes can differ, and the rows would go without a file.
/// </summary>
/// <param name="Node">The node.</param>
/// <param name="Archives">Whether it is set to archive.</param>
/// <param name="Keep">How long another node that was not seen since still counts as archiving; null for as long as it is noted.</param>
public sealed record HistoryArchiveUse(Guid Node, bool Archives, TimeSpan? Keep);

/// <summary>A stretch of whole UTC days of one history table that is past its limit and dropped at once (spec HIS §11).</summary>
/// <param name="Table">The table.</param>
/// <param name="From">The first day.</param>
/// <param name="To">The day after the last.</param>
public sealed record HistoryArchivePart(string Table, DateOnly From, DateOnly To)
{
    /// <summary>The number of days.</summary>
    public int Days => To.DayNumber - From.DayNumber;
}

/// <summary>What the archive has to do.</summary>
/// <param name="Parts">The parts that are entirely past their limit, the oldest first.</param>
/// <param name="LastProgress">When a file was last written or a part dropped; null when never.</param>
public sealed record HistoryArchivePlan(IReadOnlyList<HistoryArchivePart> Parts, DateTimeOffset? LastProgress);

/// <summary>The type of an archived column. Every column can be empty.</summary>
public enum HistoryArchiveType
{
    /// <summary>A UTC time with microseconds.</summary>
    Time,

    /// <summary>A UUID.</summary>
    Uuid,

    /// <summary>A whole number.</summary>
    Whole,

    /// <summary>A floating point number.</summary>
    Number,

    /// <summary>True or false.</summary>
    Boolean,

    /// <summary>Text; JSON for lists and objects.</summary>
    Text,
}

/// <summary>An archived column.</summary>
/// <param name="Name">The name.</param>
/// <param name="Type">The type.</param>
public sealed record HistoryArchiveColumn(string Name, HistoryArchiveType Type)
{
    /// <summary>Gets a value indicating whether files written by an older version lack the column; its values are then empty.</summary>
    public bool Added { get; init; }
}

/// <summary>The columns of an archived table.</summary>
/// <param name="Table">The table.</param>
/// <param name="Columns">The columns.</param>
/// <param name="Key">The column that identifies a row.</param>
/// <param name="Version">The column that tells a newer state of the same row; null for rows that never change.</param>
public sealed record HistoryArchiveTable(string Table, IReadOnlyList<HistoryArchiveColumn> Columns, string Key, string? Version)
{
    /// <summary>
    /// Gets the column of the event log generation that <see cref="Version"/> is counted in: a newer state has the greater (generation,
    /// version); an empty value is generation 0. Null when versions have none.
    /// </summary>
    public string? Generation { get; init; }
}

/// <summary>Rows to archive, by column.</summary>
/// <param name="Count">The number of rows.</param>
/// <param name="Columns">
/// One array per column of the table, of <c>DateTime?</c>, <c>Guid?</c>, <c>long?</c>, <c>double?</c>, <c>bool?</c> or <c>string?</c>.
/// </param>
public sealed record HistoryArchiveRows(int Count, IReadOnlyList<Array> Columns);

/// <summary>A file of the archive.</summary>
/// <param name="Number">1 for the first file of the day; later rows get further files.</param>
/// <param name="Path">The path below the archive folder, with forward slashes.</param>
/// <param name="Rows">The number of rows.</param>
/// <param name="Bytes">The size.</param>
/// <param name="Sha256">The hash of the file.</param>
public sealed record HistoryArchiveFile(int Number, string Path, long Rows, long Bytes, string Sha256);

/// <summary>What is noted about a sealed day.</summary>
/// <param name="Rows">The rows of the day in the history when all of them were found in files; null before that.</param>
/// <param name="Files">The files.</param>
public sealed record HistoryArchivedDay(long? Rows, IReadOnlyList<HistoryArchiveFile> Files);

/// <summary>Moves old history rows out to an archive (spec HIS §11).</summary>
public interface IHistoryArchiveStore
{
    /// <summary>The archived tables.</summary>
    IReadOnlyList<HistoryArchiveTable> Tables { get; }

    /// <summary>Notes that a node archives, and begins an archive pass. One node at a time can.</summary>
    /// <param name="node">The node.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The session, or null while another node archives.</returns>
    Task<IHistoryArchiveSession?> TryBeginArchiveAsync(Guid node, CancellationToken ct);
}

/// <summary>An archive pass in progress; disposing it lets another node archive. It is used by one caller at a time.</summary>
public interface IHistoryArchiveSession : IAsyncDisposable
{
    /// <summary>The identity of the archive folder in use; null before the first one.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The identity.</returns>
    Task<Guid?> GetTargetAsync(CancellationToken ct);

    /// <summary>Remembers the identity of the archive folder.</summary>
    /// <param name="id">The identity.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task SetTargetAsync(Guid id, CancellationToken ct);

    /// <summary>What has to be archived.</summary>
    /// <param name="retentionByTable">How long each table keeps its rows.</param>
    /// <param name="now">The current time.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The plan.</returns>
    Task<HistoryArchivePlan> PlanAsync(IReadOnlyDictionary<string, TimeSpan> retentionByTable, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Seals a part: from then on rows for its days go to a waiting table, and the part does not change any more. Sealing again changes nothing.
    /// </summary>
    /// <param name="part">The part.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see langword="false"/> when a day still has to be purged of personal data first.</returns>
    Task<bool> SealAsync(HistoryArchivePart part, CancellationToken ct);

    /// <summary>The number of rows of each day of a part that has any.</summary>
    /// <param name="part">The part.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows by day, the oldest first.</returns>
    Task<IReadOnlyList<(DateOnly Day, long Rows)>> CountAsync(HistoryArchivePart part, CancellationToken ct);

    /// <summary>What is noted about a sealed day.</summary>
    /// <param name="table">The table.</param>
    /// <param name="day">The day.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The notes.</returns>
    Task<HistoryArchivedDay> GetDayAsync(string table, DateOnly day, CancellationToken ct);

    /// <summary>Reads a sealed day by time, without personal columns.</summary>
    /// <param name="table">The table.</param>
    /// <param name="day">The day.</param>
    /// <param name="waiting">Whether the prepared waiting rows are read instead of the history.</param>
    /// <param name="batch">The largest number of rows at once.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows.</returns>
    IAsyncEnumerable<HistoryArchiveRows> ReadAsync(string table, DateOnly day, bool waiting, int batch, CancellationToken ct);

    /// <summary>Notes that all rows of a day in the history are in files.</summary>
    /// <param name="table">The table.</param>
    /// <param name="day">The day.</param>
    /// <param name="files">The files that are not noted yet: the one written now, and those of a pass that was cut before its note.</param>
    /// <param name="rows">The number of rows of the day in the history.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task RecordAsync(string table, DateOnly day, IReadOnlyList<HistoryArchiveFile> files, long rows, CancellationToken ct);

    /// <summary>
    /// Drops a part in one transaction, if every day still has the rows that were noted. Waits for a lock 2 s at most.
    /// </summary>
    /// <param name="part">The part.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see langword="false"/> when a day has other rows than noted; its note is then removed, and nothing is dropped.</returns>
    Task<bool> DropAsync(HistoryArchivePart part, CancellationToken ct);

    /// <summary>Removes the personal data of the waiting rows, and prepares them for the archive.</summary>
    /// <param name="pseudonyms">Gives the pseudonym of every reference in these rows.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The days with prepared rows whose own rows are in files already.</returns>
    Task<IReadOnlyList<(string Table, DateOnly Day)>> PrepareWaitingAsync(
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms,
        CancellationToken ct);

    /// <summary>Notes that the prepared waiting rows of a day are in files, and removes them. Rows that changed meanwhile stay.</summary>
    /// <param name="table">The table.</param>
    /// <param name="day">The day.</param>
    /// <param name="files">The files that are not noted yet, as for <see cref="RecordAsync"/>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task RecordWaitingAsync(string table, DateOnly day, IReadOnlyList<HistoryArchiveFile> files, CancellationToken ct);
}
