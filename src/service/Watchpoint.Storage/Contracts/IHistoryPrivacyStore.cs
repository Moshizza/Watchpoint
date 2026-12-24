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
    /// <param name="ct">Cancellation.</param>
    /// <returns>The plan.</returns>
    Task<HistoryPurgePlan> PlanAsync(DateOnly before, CancellationToken ct);

    /// <summary>Purges one day in one transaction: all of its rows, or none.</summary>
    /// <param name="day">The day.</param>
    /// <param name="pseudonyms">Gives the pseudonym of every reference of the day.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The number of rows changed.</returns>
    Task<long> PurgeDayAsync(
        HistoryPurgeDay day,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms,
        CancellationToken ct);
}

/// <summary>The references to persons in history rows and the pseudonyms that replace them (spec HIS §12).</summary>
public static class HistoryPersonReferences
{
    /// <summary>The start of every pseudonym; 16 hexadecimal digits follow.</summary>
    public const string PseudonymPrefix = "pseudonym:";

    /// <summary>The payload fields that refer to a person without a name; they are replaced, not removed.</summary>
    public static IReadOnlyList<string> Fields { get; } = ["holderRef", "credentialRef"];
}
