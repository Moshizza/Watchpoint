using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>The file in which an older version kept the time.</summary>
internal sealed record ClockGuardFileRecord(DateTimeOffset MaxSeenUtc, string Signature, string SigningKey, int Resets = 0, ClockMemory? Clock = null);

/// <summary>The file in which an older version kept the start of the trial.</summary>
internal sealed record TrialFileRecord(string InstallationId, DateTimeOffset StartedAt, string Signature, string SigningKey);

/// <summary>What the files of an older version on this node say, as far as they verify.</summary>
internal sealed record OldFiles(ClockGuardFileRecord? Clock, TrialFileRecord? Trial, StoredStatus? Status, bool Tampered);

/// <summary>
/// The records of the versions before the signed record (spec LIC §7.7). They are read once, when a site or a node has none of its own, and never written:
/// the nodes of an older version go on with them during an update.
/// </summary>
internal static class OldRecords
{
    public static OldFiles Read(LicensingOptions options)
    {
        var clock = ReadFile(options.ClockGuardFilePath, LicensingJsonContext.Default.ClockGuardFileRecord);
        var trial = ReadFile(options.TrialFilePath, LicensingJsonContext.Default.TrialFileRecord);
        var (clockFits, trialFits) = (clock is null || Verifies(clock), trial is null || Verifies(trial));
        return new OldFiles(clockFits ? clock : null, trialFits ? trial : null, ReadStatus(options.LastStatusFilePath), !(clockFits && trialFits));
    }

    public static StoredStatus? ReadStatus(string path) =>
        ReadFile(path, LicensingJsonContext.Default.StoredStatus) is { Issues: not null, Features: not null } stored && Enum.IsDefined(stored.State) ? stored : null;

    /// <summary>The first record of a site, from the tables and from the files of this node. A new installation has neither.</summary>
    /// <returns>The record, whether an older version or a backup left anything, and whether some of it does not verify.</returns>
    public static async Task<(SiteRecord Record, bool Found, bool Tampered)> TakeOverAsync(LicensingDbContext db, OldFiles files, DateTimeOffset system, TrustedKeys keys,
        CancellationToken ct)
    {
        var licences = await db.Licences.ToListAsync(ct).ConfigureAwait(false);
        var clock = await db.ClockGuard.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var trial = await db.Trial.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var checkIn = await db.CheckIns.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var open = await db.Findings.Where(f => f.ClearedAt == null).ToListAsync(ct).ConfigureAwait(false);

        // Ordered by id (UUID v7), not by time: SQLite cannot order by DateTimeOffset.
        var first = await db.StatusHistory.OrderBy(h => h.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var last = await db.StatusHistory.OrderByDescending(h => h.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        var clockRow = clock is null ? null : new ClockGuardFileRecord(clock.MaxSeenUtc, clock.Signature, clock.SigningKey, clock.Resets);
        var trialRow = trial is null ? null : new TrialFileRecord(trial.InstallationId, trial.StartedAt, trial.Signature, trial.SigningKey);
        var tampered = files.Tampered || (clockRow is not null && !Verifies(clockRow)) || (trialRow is not null && !Verifies(trialRow));
        var times = new[] { clockRow, files.Clock }.OfType<ClockGuardFileRecord>().Where(Verifies).OrderByDescending(r => r.Resets).ThenByDescending(r => r.MaxSeenUtc);
        var starts = new[] { trialRow, files.Trial }.OfType<TrialFileRecord>().Where(Verifies).Select(r => (DateTimeOffset?)r.StartedAt).ToList();
        if (starts.Count == 0 && licences.Count == 0)
        {
            // Without a start that verifies, the trial is as old as the first thing that is known of the site.
            starts.Add(first?.At);
        }

        var best = times.FirstOrDefault();
        var now = best?.MaxSeenUtc ?? last?.At ?? system;
        var current = licences.FirstOrDefault(l => l.Current);
        var imported = licences.Where(l => current is not null && l.LicenceId == current.LicenceId && l.Version == current.Version).Select(l => (DateTimeOffset?)l.ImportedAt).Min();
        var record = new SiteRecord
        {
            Resets = best?.Resets ?? 0,
            Time = now,
            TrialStart = starts.Min(),
            Validated = checkIn?.LastSuccessAt is { } success && checkIn.LicenceId == current?.LicenceId && !(imported > success) ? success : imported,
            Current = current is null ? null : new LicenceVersion(current.LicenceId, current.Version),
            Licences = licences.GroupBy(l => l.LicenceId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Max(l => l.Version), StringComparer.Ordinal),
            LastIssued = licences.Select(l => l.IssuedAt ?? (LicenceDocument.Parse(l.Document, keys).TryGetValue(out var document, out _) ? document.Payload.IssuedAt : null)).Max(),
            Findings = [.. open.Where(f => f.Kind is not (nameof(LicenceIssueKind.ClockRollback) or nameof(LicenceIssueKind.ClockAhead))).Select(Keep)],
        };
        return (record, best is not null || licences.Count > 0 || first is not null || trial is not null || files.Trial is not null, tampered);

        // What the last evaluation of this node says as well goes on. What only the database says may be the state of an old backup.
        KeptFinding Keep(LicenceFindingRecord f)
        {
            var known = files.Status?.Issues.Any(i => i.Kind.ToString() == f.Kind) == true;
            return known || (f.GraceUntil is null && f.EndedAt is null)
                ? new KeptFinding(f.Kind, f.Node, f.Since, f.GraceUntil, f.EndedAt)
                : new KeptFinding(f.Kind, f.Node, f.Since, now + SiteRecord.AfterRestore, null);
        }
    }

    private static T? ReadFile<T>(string path, JsonTypeInfo<T> type)
        where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), type) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A record that was never reset is signed without the count. The first versions signed every tick, and the database kept one in ten.
    private static bool Verifies(ClockGuardFileRecord record) => Enumerable.Range(0, (int)TimeSpan.TicksPerMicrosecond).Any(lost =>
    {
        var text = record.MaxSeenUtc.AddTicks(lost).ToString("O", CultureInfo.InvariantCulture);
        return Verifies(record.SigningKey, record.Signature, record.Resets == 0 ? text : string.Create(CultureInfo.InvariantCulture, $"{record.Resets}|{text}"));
    });

    private static bool Verifies(TrialFileRecord record) =>
        Verifies(record.SigningKey, record.Signature, record.InstallationId + "|" + record.StartedAt.ToString("O", CultureInfo.InvariantCulture));

    private static bool Verifies(string? key, string? signature, string text)
    {
        try
        {
            return key is not null && signature is not null
                && CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(Convert.FromBase64String(key), Encoding.UTF8.GetBytes(text)), Convert.FromBase64String(signature));
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
