using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>The clock guard's local file content, mirroring one row of <see cref="ClockGuardRecord"/> (spec LIC §7.6).</summary>
/// <param name="MaxSeenUtc">The maximum UTC time observed.</param>
/// <param name="Signature">The HMAC-SHA256 signature (base64), over <paramref name="MaxSeenUtc"/> with <paramref name="SigningKey"/>.</param>
/// <param name="SigningKey">The signing key (base64).</param>
internal sealed record ClockGuardFileRecord(DateTimeOffset MaxSeenUtc, string Signature, string SigningKey);

/// <summary>The outcome of a clock guard check (spec LIC §7.6).</summary>
/// <param name="MaxSeenUtc">The maximum UTC time observed across all checks (including this one).</param>
/// <param name="RolledBack">Whether the current time is more than 24h before <paramref name="MaxSeenUtc"/>.</param>
/// <param name="Tampered">Whether the database row or the local file fails to verify.</param>
internal sealed record ClockGuardResult(DateTimeOffset MaxSeenUtc, bool RolledBack, bool Tampered);

/// <summary>
/// Detects a rolled-back or tampered system clock (spec LIC §7.6): persists the maximum UTC time ever observed,
/// signed (HMAC-SHA256, a key generated once and kept alongside the value), in both the database and a local
/// file of each node. The two are merged by taking the larger value, so resetting one of them does not turn the
/// clock back; a record whose signature does not verify is flagged as tampering.
/// </summary>
/// <param name="dbFactory">Factory for the licensing database context.</param>
/// <param name="filePath">The local file path (see <see cref="LicensingOptions.ClockGuardFilePath"/>).</param>
/// <param name="time">Time provider.</param>
internal sealed class ClockGuard(IDbContextFactory<LicensingDbContext> dbFactory, string filePath, TimeProvider time)
{
    /// <summary>The rollback tolerance (spec LIC §7.6).</summary>
    public static readonly TimeSpan RollbackTolerance = TimeSpan.FromHours(24);

    private const int RowId = 1;

    /// <summary>Loads the current state, reconciles it with the current time, and persists the result.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The check result.</returns>
    public async Task<ClockGuardResult> CheckAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var dbRecord = await db.ClockGuard.AsTracking().FirstOrDefaultAsync(r => r.Id == RowId, ct).ConfigureAwait(false);
        var fileRecord = ReadFile();

        // The row is shared by the nodes of a site, the file belongs to one node, and the two are not written at once: they
        // differ on a second node, after a restore of the database and after a stop between the writes. None of that is
        // tampering, so the largest value that verifies counts. Only a record that does not verify was edited.
        byte[]? key = null;
        DateTimeOffset? seen = null;
        var tampered = false;
        foreach (var (signingKey, max, signature) in new[]
        {
            dbRecord is null ? default : (dbRecord.SigningKey, dbRecord.MaxSeenUtc, dbRecord.Signature),
            fileRecord is null ? default : (fileRecord.SigningKey, fileRecord.MaxSeenUtc, fileRecord.Signature),
        })
        {
            if (signingKey is null)
            {
                continue;
            }

            if (!TryVerify(signingKey, max, signature, out var verifiedKey))
            {
                tampered = true;
                continue;
            }

            key ??= verifiedKey;
            seen = seen is { } other && other > max ? other : max;
        }

        key ??= RandomNumberGenerator.GetBytes(32);
        var maxSeen = seen ?? now;

        var rolledBack = now < maxSeen - RollbackTolerance;
        var newMax = now > maxSeen ? now : maxSeen;
        await PersistAsync(db, dbRecord, key, newMax, ct).ConfigureAwait(false);
        return new ClockGuardResult(newMax, rolledBack, tampered);
    }

    private async Task PersistAsync(LicensingDbContext db, ClockGuardRecord? existing, byte[] key, DateTimeOffset maxSeen, CancellationToken ct)
    {
        var signature = Sign(key, maxSeen);
        var keyBase64 = Convert.ToBase64String(key);
        if (existing is null)
        {
            db.ClockGuard.Add(new ClockGuardRecord { Id = RowId, MaxSeenUtc = maxSeen, Signature = signature, SigningKey = keyBase64 });
        }
        else
        {
            existing.MaxSeenUtc = maxSeen;
            existing.Signature = signature;
            existing.SigningKey = keyBase64;
        }

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException) when (existing is null)
        {
            // Another node created the row first; the next check reads it.
        }

        WriteFile(new ClockGuardFileRecord(maxSeen, signature, keyBase64));
    }

    private ClockGuardFileRecord? ReadFile()
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(filePath), LicensingJsonContext.Default.ClockGuardFileRecord);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteFile(ClockGuardFileRecord record)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        AtomicFile.Write(filePath, JsonSerializer.Serialize(record, LicensingJsonContext.Default.ClockGuardFileRecord));
    }

    private static string Sign(byte[] key, DateTimeOffset maxSeen)
    {
        var bytes = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(maxSeen.ToString("O", CultureInfo.InvariantCulture)));
        return Convert.ToBase64String(bytes);
    }

    private static bool TryVerify(string signingKey, DateTimeOffset maxSeen, string signature, out byte[] key)
    {
        try
        {
            key = Convert.FromBase64String(signingKey);
            return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(Sign(key, maxSeen)), Convert.FromBase64String(signature));
        }
        catch (FormatException)
        {
            key = [];
            return false;
        }
    }
}
