namespace Watchpoint.Storage.Contracts;

/// <summary>A field of an event kind that carries personal data (spec MOD, <c>personalData</c>).</summary>
/// <param name="Kind">The event kind, e.g. <c>accessEvents.granted</c>.</param>
/// <param name="Field">The payload field, e.g. <c>holderName</c>.</param>
public sealed record HistoryPersonalField(string Kind, string Field);

/// <summary>One UTC day of one history table, the unit of the privacy purge (spec HIS §12).</summary>
/// <param name="Table">The table.</param>
/// <param name="Day">The day.</param>
public sealed record HistoryPurgeDay(string Table, DateOnly Day);

/// <summary>What the privacy purge has to do.</summary>
/// <param name="Days">The days to purge: events before the other tables, the oldest first.</param>
/// <param name="FirstPurge">When the first day was purged on this database; null when none was.</param>
public sealed record HistoryPurgePlan(IReadOnlyList<HistoryPurgeDay> Days, DateTimeOffset? FirstPurge);

/// <summary>What the history holds about one person (spec HIS §12).</summary>
/// <param name="Rows">The rows that refer to the person, by table.</param>
/// <param name="AlarmTitlesByName">
/// Alarm timeline rows without a reference whose title holds only names found in the events of the person. Another person of the same name has the
/// same title.
/// </param>
/// <param name="First">The oldest row; null without rows.</param>
/// <param name="Last">The newest row; null without rows.</param>
/// <param name="RelatedReferences">The other references in the same events, e.g. the cards of a holder; at most 100.</param>
/// <param name="Sample">The newest events, without personal data.</param>
public sealed record HistorySubject(
    IReadOnlyDictionary<string, long> Rows,
    long AlarmTitlesByName,
    DateTimeOffset? First,
    DateTimeOffset? Last,
    IReadOnlyList<string> RelatedReferences,
    IReadOnlyList<HistorySubjectEvent> Sample);

/// <summary>An event that refers to a person.</summary>
/// <param name="Id">The event.</param>
/// <param name="Time">When it was received.</param>
/// <param name="Kind">The event kind.</param>
/// <param name="SourceName">The name of the device.</param>
public sealed record HistorySubjectEvent(Guid Id, DateTimeOffset Time, string Kind, string? SourceName);

/// <summary>A row that refers to a person, with its personal data.</summary>
/// <param name="Table">The table.</param>
/// <param name="Json">The row as a JSON object.</param>
public sealed record HistorySubjectRow(string Table, string Json);

/// <summary>Finds and removes the personal data of old history rows (spec HIS §12).</summary>
public interface IHistoryPrivacyStore
{
    /// <summary>Begins a purge. One node at a time can.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The session, or null while another node purges.</returns>
    Task<IHistoryPurgeSession?> TryBeginPurgeAsync(CancellationToken ct);

    /// <summary>Counts the rows older than <paramref name="before"/> that still carry personal data; changes nothing.</summary>
    /// <param name="before">The limit.</param>
    /// <param name="fields">The personal fields known now.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows by table.</returns>
    Task<IReadOnlyDictionary<string, long>> CountPersonalRowsAsync(DateTimeOffset before, IReadOnlyCollection<HistoryPersonalField> fields, CancellationToken ct);

    /// <summary>Finds what refers to a person; changes nothing. It reads all history.</summary>
    /// <param name="person">The reference, of a holder or of a credential.</param>
    /// <param name="fields">The personal fields known now.</param>
    /// <param name="sample">The largest number of events to return.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The summary.</returns>
    Task<HistorySubject> FindSubjectAsync(string person, IReadOnlyCollection<HistoryPersonalField> fields, int sample, CancellationToken ct);

    /// <summary>Reads the rows that refer to a person, table by table, the oldest first.</summary>
    /// <param name="person">The reference.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows.</returns>
    IAsyncEnumerable<HistorySubjectRow> ReadSubjectAsync(string person, CancellationToken ct);

    /// <summary>
    /// Begins to erase a person. It can run beside a purge: the two only wait for each other's day. An erase that was cut is finished by a new
    /// one.
    /// </summary>
    /// <param name="person">The reference.</param>
    /// <param name="fields">The personal fields known now.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The session.</returns>
    Task<IHistoryEraseSession> BeginEraseAsync(string person, IReadOnlyCollection<HistoryPersonalField> fields, CancellationToken ct);
}

/// <summary>The removal of the personal data in the rows of one person.</summary>
public interface IHistoryEraseSession : IAsyncDisposable
{
    /// <summary>
    /// The days with rows of the person, in the order to erase them: the events last, because the names in alarm titles are known from them.
    /// </summary>
    IReadOnlyList<HistoryPurgeDay> Days { get; }

    /// <summary>Erases the person in one day, in one transaction: all of its rows, or none.</summary>
    /// <param name="day">The day.</param>
    /// <param name="pseudonyms">Gives the pseudonym of every reference in these rows.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The number of rows changed.</returns>
    Task<long> EraseDayAsync(
        HistoryPurgeDay day,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms,
        CancellationToken ct);
}

/// <summary>A purge in progress; disposing it lets another node purge.</summary>
public interface IHistoryPurgeSession : IAsyncDisposable
{
    /// <summary>Remembers personal fields. They are never forgotten: a package that declared one can be removed, its rows stay.</summary>
    /// <param name="fields">The fields.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task AddPersonalFieldsAsync(IReadOnlyCollection<HistoryPersonalField> fields, CancellationToken ct);

    /// <summary>The days before <paramref name="before"/> that are not purged, or that got rows since.</summary>
    /// <param name="before">The first day that keeps its personal data.</param>
    /// <param name="sooner">Tables whose rows leave for the archive before that: the first day of each that stays.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The plan.</returns>
    Task<HistoryPurgePlan> PlanAsync(DateOnly before, IReadOnlyDictionary<string, DateOnly> sooner, CancellationToken ct);

    /// <summary>Purges one day in one transaction: all of its rows, or none.</summary>
    /// <param name="day">The day.</param>
    /// <param name="pseudonyms">Gives the pseudonym of every reference of the day.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The number of rows changed.</returns>
    Task<long> PurgeDayAsync(
        HistoryPurgeDay day,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms,
        CancellationToken ct);

    /// <summary>Forgets the bookkeeping of the days whose rows retention has dropped.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task ForgetDroppedDaysAsync(CancellationToken ct);
}

/// <summary>The references to persons in history rows and the pseudonyms that replace them (spec HIS §12).</summary>
public static class HistoryPersonReferences
{
    /// <summary>The start of every pseudonym; 16 hexadecimal digits follow.</summary>
    public const string PseudonymPrefix = "pseudonym:";

    /// <summary>The payload fields that refer to a person without a name; they are replaced, not removed.</summary>
    public static IReadOnlyList<string> Fields { get; } = ["holderRef", "credentialRef"];
}
