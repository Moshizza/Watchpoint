using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Contracts;

/// <summary>What the next privacy purge would change (spec HIS §12).</summary>
/// <param name="Before">Rows received before this instant lose their personal data.</param>
/// <param name="Rows">The rows that still carry personal data, by table.</param>
public sealed record HistoryPurgePreview(DateTimeOffset Before, IReadOnlyDictionary<string, long> Rows);

/// <summary>What an erase changed (spec HIS §12).</summary>
/// <param name="Days">The number of days of a table with a changed row.</param>
/// <param name="Rows">The rows changed, by table.</param>
public sealed record HistoryErasure(int Days, IReadOnlyDictionary<string, long> Rows);

/// <summary>The personal data in the history (spec HIS §12).</summary>
public interface IHistoryPrivacy
{
    /// <summary>A dry run of the purge: counts the rows, changes nothing. It reads all history past the limit.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The preview.</returns>
    Task<HistoryPurgePreview> PreviewPurgeAsync(CancellationToken ct);

    /// <summary>Finds what the history holds about a person. It reads all history.</summary>
    /// <param name="person">The reference, of a holder or of a credential.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The summary.</returns>
    Task<HistorySubject> FindSubjectAsync(string person, CancellationToken ct);

    /// <summary>Reads the rows that refer to a person, with their personal data.</summary>
    /// <param name="person">The reference.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows, table by table, the oldest first.</returns>
    IAsyncEnumerable<HistorySubjectRow> ReadSubjectAsync(string person, CancellationToken ct);

    /// <summary>
    /// Erases a person from what is recorded now, however young. The pseudonyms come from a key that exists only during the call. After a failure the days
    /// already done stay done; a new call does the others.
    /// </summary>
    /// <param name="person">The reference.</param>
    /// <param name="changed">Called after every day with the result until then and the part done (0–100).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What was changed.</returns>
    Task<HistoryErasure> EraseSubjectAsync(string person, Action<HistoryErasure, int> changed, CancellationToken ct);
}
