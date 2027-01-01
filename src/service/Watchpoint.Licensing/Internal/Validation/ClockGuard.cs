using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>The clock guard's local file content, mirroring one row of <see cref="ClockGuardRecord"/> (spec LIC §7.6).</summary>
/// <param name="MaxSeenUtc">The maximum UTC time observed.</param>
/// <param name="Signature">The HMAC-SHA256 signature (base64), over <paramref name="MaxSeenUtc"/> with <paramref name="SigningKey"/>.</param>
/// <param name="SigningKey">The signing key (base64).</param>
/// <param name="Resets">How often the guard was reset; a record of an earlier count no longer counts.</param>
/// <param name="Clock">What this node keeps of its own clock; none in a file of an older version.</param>
/// <param name="Pause">The time off that is not counted yet.</param>
internal sealed record ClockGuardFileRecord(DateTimeOffset MaxSeenUtc, string Signature, string SigningKey, int Resets = 0, ClockMemory? Clock = null, LicencePause? Pause = null);

/// <summary>How long this node, and the whole site, did not run.</summary>
internal sealed record LicencePause(TimeSpan Node, TimeSpan Site)
{
    public static readonly LicencePause None = new(TimeSpan.Zero, TimeSpan.Zero);
}

/// <summary>The outcome of a clock guard check (spec LIC §7.6).</summary>
/// <param name="MaxSeenUtc">The time of the licence (<see cref="LicenceClock"/>): the latest that counts.</param>
/// <param name="RolledBack">Whether the system clock is behind it by more than a usual correction.</param>
/// <param name="Tampered">Whether the database row or the local file fails to verify.</param>
internal sealed record ClockGuardResult(DateTimeOffset MaxSeenUtc, bool RolledBack, bool Tampered);

/// <summary>
/// Keeps the time of the licence (spec LIC §7.6): persists the latest that counts,
/// signed (HMAC-SHA256, a key generated once and kept alongside the value), in both the database and a local
/// file of each node. The two are merged by taking the larger value, so resetting one of them does not turn the
/// clock back; a record whose signature does not verify is flagged as tampering.
/// </summary>
/// <param name="dbFactory">Factory for the licensing database context.</param>
/// <param name="filePath">The local file path (see <see cref="LicensingOptions.ClockGuardFilePath"/>).</param>
/// <param name="time">Time provider.</param>
/// <param name="machine">Since when the machine runs.</param>
internal sealed class ClockGuard(IDbContextFactory<LicensingDbContext> dbFactory, string filePath, TimeProvider time, IMachineRun? machine = null)
    : IDisposable
{
    private const int RowId = 1;
    private const int Attempts = 3;

    private int? _resets;
    private LicencePause? _pause;
    private ClockGuardFileRecord? _written;

    /// <summary>Gets the time of the licence.</summary>
    public LicenceClock Clock { get; } = new(time, machine ?? new MachineRun());

    // One check or reset at a time on this node; the other nodes are kept apart by the row's count of resets.
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Called between the read and the write of the row, for tests of what another node does meanwhile.</summary>
    public Func<Task>? BeforeWrite { get; set; }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>Loads the current state, reconciles it with the current time, and persists the result.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The check result.</returns>
    public Task<ClockGuardResult> CheckAsync(CancellationToken ct) => RunAsync(() => CheckOnceAsync(ct), ct);

    private async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await action().ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt < Attempts && ex is DbUpdateException or StorageException)
                {
                    // Another node created the row or reset it since it was read: read it again.
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // PostgreSQL keeps microseconds: what is signed must be what will be read back.
    private static DateTimeOffset Cut(DateTimeOffset at) => at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMicrosecond));

    private async Task<ClockGuardResult> CheckOnceAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var dbRecord = await db.ClockGuard.AsTracking().FirstOrDefaultAsync(r => r.Id == RowId, ct).ConfigureAwait(false);
        var fileRecord = ReadFile();

        // The row is shared by the nodes of a site, the file belongs to one node, and the two are not written at once: they
        // differ on a second node, after a restore of the database and after a stop between the writes. None of that is
        // tampering, so the largest value that verifies counts. Only a record that does not verify was edited.
        byte[]? key = null;
        DateTimeOffset? seen = null;
        var resets = 0;
        var tampered = false;
        foreach (var (signingKey, max, signature, count) in new[]
        {
            dbRecord is null ? default : (dbRecord.SigningKey, dbRecord.MaxSeenUtc, dbRecord.Signature, dbRecord.Resets),
            fileRecord is null ? default : (fileRecord.SigningKey, fileRecord.MaxSeenUtc, fileRecord.Signature, fileRecord.Resets),
        })
        {
            if (signingKey is null)
            {
                continue;
            }

            if (!TryVerify(signingKey, max, count, signature, out var verifiedKey))
            {
                tampered = true;
                continue;
            }

            key ??= verifiedKey;
            if (seen is null || count > resets || (count == resets && max > seen))
            {
                (seen, resets) = (max, count);
            }
        }

        key ??= RandomNumberGenerator.GetBytes(32);
        Clock.Start(seen, fileRecord is { } own && own.Resets == resets ? own.Clock : null);
        if (seen is { } latest)
        {
            if (_resets is { } known && resets > known)
            {
                // Another node put the time right.
                Clock.Reset(latest);
            }

            Clock.Learn(latest);
        }

        _resets = resets;
        var now = Cut(Clock.Now);

        // The site did not run only when no other node went on with its time meanwhile.
        var leap = Clock.TakeLeap();
        var site = dbRecord is { } row && row.Resets == resets && now - row.MaxSeenUtc < leap ? now - row.MaxSeenUtc : leap;
        _pause ??= fileRecord?.Pause ?? LicencePause.None;
        _pause = new LicencePause(_pause.Node + leap, _pause.Site + (site > LicenceClock.Usual ? site : TimeSpan.Zero));
        await PersistAsync(db, dbRecord, key, now, resets, ct).ConfigureAwait(false);
        return new ClockGuardResult(now, Clock.Behind is not null, tampered);
    }

    /// <summary>The time off that the times of grace do not know yet. It is kept, also over a restart, until <see cref="PauseCountedAsync"/>.</summary>
    public LicencePause Pause => _pause ?? LicencePause.None;

    /// <summary>A pause was added to the times of grace.</summary>
    /// <param name="counted">The pause.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task PauseCountedAsync(LicencePause counted, CancellationToken ct)
    {
        if (counted == LicencePause.None)
        {
            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _pause = new LicencePause(Pause.Node - counted.Node, Pause.Site - counted.Site);
            if (_written is { } last)
            {
                WriteFile(last with { Pause = _pause });
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Starts again from the current time (spec LIC §9): the clock was ahead and has been corrected. The count of resets
    /// makes the older records of the other nodes worthless. A time of grace has as much left as before.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> when a later time than now had been seen.</returns>
    public Task<bool> ResetAsync(CancellationToken ct) => RunAsync(
        async () =>
        {
            var current = await CheckOnceAsync(ct).ConfigureAwait(false);
            var now = Cut(time.GetUtcNow());
            if (current.MaxSeenUtc <= now)
            {
                return false;
            }

            await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var row = await db.ClockGuard.AsTracking().FirstAsync(r => r.Id == RowId, ct).ConfigureAwait(false);
            foreach (var finding in await db.Findings.AsTracking().Where(f => f.ClearedAt == null && f.EndedAt == null && f.GraceUntil != null).ToListAsync(ct).ConfigureAwait(false))
            {
                // One that is over by now, and was not looked at since, is left to the next evaluation.
                finding.GraceUntil -= finding.GraceUntil > current.MaxSeenUtc ? current.MaxSeenUtc - now : TimeSpan.Zero;
            }

            Clock.Reset();
            await PersistAsync(db, row, Convert.FromBase64String(row.SigningKey), now, row.Resets + 1, ct).ConfigureAwait(false);
            _resets = row.Resets;
            return true;
        },
        ct);

    private async Task PersistAsync(LicensingDbContext db, ClockGuardRecord? existing, byte[] key, DateTimeOffset maxSeen, int resets, CancellationToken ct)
    {
        var signature = Sign(key, maxSeen, resets);
        var keyBase64 = Convert.ToBase64String(key);
        if (existing is null)
        {
            db.ClockGuard.Add(new ClockGuardRecord { Id = RowId, MaxSeenUtc = maxSeen, Signature = signature, SigningKey = keyBase64, Resets = resets });
        }
        else
        {
            existing.MaxSeenUtc = maxSeen;
            existing.Signature = signature;
            existing.SigningKey = keyBase64;
            existing.Resets = resets;

            // Written even when nothing changed: the write is what finds out that another node reset the row since it was read.
            db.Entry(existing).Property(r => r.Resets).IsModified = true;
        }

        if (BeforeWrite is { } pause)
        {
            await pause().ConfigureAwait(false);
        }

        // The file goes first: it alone holds the pause, and a row with the new time would hide it after a stop between the two. A reset counts
        // only once the row has it.
        var record = new ClockGuardFileRecord(maxSeen, signature, keyBase64, resets, Clock.Keep(), _pause);
        var reset = existing is not null && resets > db.Entry(existing).Property(r => r.Resets).OriginalValue;
        if (!reset)
        {
            WriteFile(record);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (reset)
        {
            WriteFile(record);
        }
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
        _written = record;
    }

    // A record that was never reset is signed as before, so that the records of older versions still verify.
    private static string Sign(byte[] key, DateTimeOffset maxSeen, int resets)
    {
        var text = maxSeen.ToString("O", CultureInfo.InvariantCulture);
        var bytes = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(resets == 0 ? text : string.Create(CultureInfo.InvariantCulture, $"{resets}|{text}")));
        return Convert.ToBase64String(bytes);
    }

    private static bool TryVerify(string signingKey, DateTimeOffset maxSeen, int resets, string signature, out byte[] key)
    {
        try
        {
            key = Convert.FromBase64String(signingKey);
            var expected = Convert.FromBase64String(signature);

            // Older versions signed every tick, and the database kept one in ten: the value signed is within that microsecond.
            for (var lost = 0; lost < TimeSpan.TicksPerMicrosecond; lost++)
            {
                if (CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(Sign(key, maxSeen.AddTicks(lost), resets)), expected))
                {
                    return true;
                }
            }

            return false;
        }
        catch (FormatException)
        {
            key = [];
            return false;
        }
    }
}
