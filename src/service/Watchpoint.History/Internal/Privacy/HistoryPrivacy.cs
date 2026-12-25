using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Privacy;

/// <summary>The dry run of the purge and the requests about one person (spec HIS §12).</summary>
internal sealed class HistoryPrivacy(
    IHistoryStore store, PersonalFields fields, PrivacyPurger purger, HistorySettings settings, TimeProvider time, ILogger<HistoryPrivacy> logger) : IHistoryPrivacy
{
    private const int SampleEvents = 20;
    private const int MaxAttempts = 5;
    private const int KeyBytes = 32;

    public Task<HistoryPurgePreview> PreviewPurgeAsync(CancellationToken ct) => purger.PreviewPurgeAsync(ct);

    public Task<HistorySubject> FindSubjectAsync(string person, CancellationToken ct) => store.Privacy.FindSubjectAsync(person, fields.All(), SampleEvents, ct);

    public IAsyncEnumerable<HistorySubjectRow> ReadSubjectAsync(string person, CancellationToken ct) => store.Privacy.ReadSubjectAsync(person, ct);

    public async Task<HistoryErasure> EraseSubjectAsync(string person, Action<HistoryErasure, int> changed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changed);

        // Never stored: once this method returns, nobody can compute the pseudonyms again.
        var key = RandomNumberGenerator.GetBytes(KeyBytes);
        try
        {
            var result = new HistoryErasure(0, new Dictionary<string, long>(StringComparer.Ordinal));
            var retry = settings.RetryDelayMin;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await EraseAsync().ConfigureAwait(false);
                    return result;
                }
                catch (DbException ex) when (ex.IsTransient && attempt < MaxAttempts)
                {
                    // For example a compression that holds the chunk. What is left is looked up again.
                    HistoryLog.PrivacyEraseRetried(logger, ex.GetType().Name, attempt);
                    await Task.Delay(retry, time, ct).ConfigureAwait(false);
                    retry += retry;
                }
            }

            async Task EraseAsync()
            {
                var session = await store.Privacy.BeginEraseAsync(person, fields.All(), ct).ConfigureAwait(false);
                await using (session.ConfigureAwait(false))
                {
                    for (var i = 0; i < session.Days.Count; i++)
                    {
                        var day = session.Days[i];
                        var started = time.GetTimestamp();
                        var rows = await session.EraseDayAsync(day, (references, _) => ValueTask.FromResult(Pseudonyms(key, day.Day, references)), ct).ConfigureAwait(false);
                        if (rows > 0)
                        {
                            var all = new Dictionary<string, long>(result.Rows, StringComparer.Ordinal);
                            all[day.Table] = all.GetValueOrDefault(day.Table) + rows;
                            result = new HistoryErasure(result.Days + 1, all);
                        }

                        changed(result, 100 * (i + 1) / session.Days.Count);
                        if (i + 1 < session.Days.Count)
                        {
                            // Leaves the database time for the recording, like the purge.
                            var took = time.GetElapsedTime(started);
                            await Task.Delay(took < settings.PrivacyRestMax ? took : settings.PrivacyRestMax, time, ct).ConfigureAwait(false);
                        }
                    }
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Another key for every month, like the purge: the rows of the person can be grouped within a month, not over months.</summary>
    private static IReadOnlyDictionary<string, string> Pseudonyms(byte[] key, DateOnly day, IReadOnlyList<string> references) =>
        PseudonymKeys.Replace(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(day.ToString("yyyy-MM", CultureInfo.InvariantCulture))), references);
}
