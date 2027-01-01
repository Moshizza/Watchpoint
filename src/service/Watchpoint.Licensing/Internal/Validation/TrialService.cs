using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>The signed start of the trial, as the database row and each node's file hold it.</summary>
internal sealed record TrialFileRecord(string InstallationId, DateTimeOffset StartedAt, string Signature, string SigningKey);

/// <summary>What is known of the trial: when it started, and whether a record of it did not verify.</summary>
internal sealed record TrialState(DateTimeOffset? StartedAt, bool Tampered);

/// <summary>
/// The trial of an installation that never had a licence (spec LIC §9): 30 days from the first evaluation. Its start is
/// kept in the database and in a file of each node, signed; the earliest that verifies counts, so that removing one of
/// them starts no second trial.
/// </summary>
internal sealed class TrialService(IDbContextFactory<LicensingDbContext> dbFactory, string filePath, TimeProvider time, Func<DateTimeOffset>? now = null)
{
    public static readonly TimeSpan Length = TimeSpan.FromDays(30);

    public const int DeviceUnits = 50;

    /// <summary>How long before its end the trial's end is announced.</summary>
    public static readonly TimeSpan EndingNotice = TimeSpan.FromDays(7);

    /// <summary>Called right before the row is inserted, for tests of what another node does meanwhile.</summary>
    public Func<Task>? BeforeStore { get; set; }

    public async Task<TrialState> EnsureAsync(string installationId, bool everLicensed, CancellationToken ct)
    {
        try
        {
            return await EnsureOnceAsync(installationId, everLicensed, ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (UniqueViolation.Is(ex))
        {
            // Another node started the trial at this moment: read its row.
            return await EnsureOnceAsync(installationId, everLicensed, ct).ConfigureAwait(false);
        }
    }

    private async Task<TrialState> EnsureOnceAsync(string installationId, bool everLicensed, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Trial.AsTracking().FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var file = ReadFile();
        var records = new[]
        {
            row is null ? null : new TrialFileRecord(row.InstallationId, row.StartedAt, row.Signature, row.SigningKey),
            file,
        };
        var earliest = records.OfType<TrialFileRecord>().Where(Verifies).MinBy(r => r.StartedAt);
        var tampered = records.OfType<TrialFileRecord>().Any(r => !Verifies(r));

        if (earliest is null)
        {
            if (everLicensed || tampered)
            {
                return new TrialState(null, tampered);
            }

            var key = RandomNumberGenerator.GetBytes(32);
            // PostgreSQL keeps microseconds: what is signed must be what will be read back.
            var start = now?.Invoke() ?? time.GetUtcNow();
            start = start.AddTicks(-(start.Ticks % TimeSpan.TicksPerMicrosecond));
            earliest = new TrialFileRecord(installationId, start, Sign(key, installationId, start), Convert.ToBase64String(key));
        }

        if (row is null)
        {
            db.Trial.Add(new TrialRecord
            {
                InstallationId = earliest.InstallationId,
                StartedAt = earliest.StartedAt,
                Signature = earliest.Signature,
                SigningKey = earliest.SigningKey,
            });
            if (BeforeStore is { } pause)
            {
                await pause().ConfigureAwait(false);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        if (file != earliest)
        {
            AtomicFile.Write(filePath, JsonSerializer.Serialize(earliest, LicensingJsonContext.Default.TrialFileRecord));
        }

        return new TrialState(earliest.StartedAt, tampered);
    }

    private TrialFileRecord? ReadFile()
    {
        try
        {
            return File.Exists(filePath) ? JsonSerializer.Deserialize(File.ReadAllText(filePath), LicensingJsonContext.Default.TrialFileRecord) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool Verifies(TrialFileRecord record)
    {
        try
        {
            return record is { InstallationId: not null, Signature: not null, SigningKey: not null }
                && CryptographicOperations.FixedTimeEquals(
                    Convert.FromBase64String(Sign(Convert.FromBase64String(record.SigningKey), record.InstallationId, record.StartedAt)),
                    Convert.FromBase64String(record.Signature));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string Sign(byte[] key, string installationId, DateTimeOffset startedAt) =>
        Convert.ToBase64String(HMACSHA256.HashData(key,
            Encoding.UTF8.GetBytes(installationId + "|" + startedAt.ToString("O", CultureInfo.InvariantCulture))));
}
