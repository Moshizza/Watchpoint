namespace Watchpoint.History.Contracts;

/// <summary>What the next privacy purge would change (spec HIS §12).</summary>
/// <param name="Before">Rows received before this instant lose their personal data.</param>
/// <param name="Rows">The rows that still carry personal data, by table.</param>
public sealed record HistoryPurgePreview(DateTimeOffset Before, IReadOnlyDictionary<string, long> Rows);

/// <summary>The personal data in the history (spec HIS §12).</summary>
public interface IHistoryPrivacy
{
    /// <summary>A dry run of the purge: counts the rows, changes nothing. It reads all history past the limit.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The preview.</returns>
    Task<HistoryPurgePreview> PreviewPurgeAsync(CancellationToken ct);
}
