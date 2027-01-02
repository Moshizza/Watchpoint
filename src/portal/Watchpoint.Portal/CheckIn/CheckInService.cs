using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Requests;
using Watchpoint.Portal.Sites;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.CheckIn;

/// <summary>One check-in of a site; the last <see cref="CheckInService.Kept"/> of an installation are kept.</summary>
internal sealed class CheckInEntry
{
    public long Id { get; init; }

    public required string InstallationId { get; init; }

    public DateTimeOffset At { get; init; }

    public required string LicenceId { get; init; }

    public int Version { get; init; }

    /// <summary>The site's counts, as JSON.</summary>
    public required string Usage { get; init; }

    public string? Address { get; init; }
}

/// <summary>The daily check-in of the sites with an online-validated licence (spec LPT §8).</summary>
internal sealed class CheckInService(PortalDbContext db, SiteRegister sites, AnswerKey answers, TimeProvider time)
{
    public const int Kept = 30;
    private const int MostInADay = 24;
    private const int TooSoonInAWeek = 3;
    private static readonly TimeSpan _skew = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _tooSoon = TimeSpan.FromHours(12);

    /// <returns>The signed answer.</returns>
    public async Task<Outcome<string>> CheckInAsync(string body, string? address, CancellationToken ct)
    {
        if (SiteDocuments.ReadCheckIn(body) is not var (checkIn, sentAt, signed))
        {
            return Problems.CheckInInvalid;
        }

        // Before anything is written: a check-in that gets no answer must not count as one.
        if (!answers.IsReady)
        {
            return Problems.CheckInUnavailable;
        }

        var now = time.GetUtcNow();
        if ((now - sentAt).Duration() > _skew)
        {
            return Problems.CheckInClock;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await sites.LockAsync(checkIn.InstallationId, ct) is not { } installation)
        {
            return Problems.CheckInRefused;
        }

        if (!installation.PublicKey.AsSpan().SequenceEqual(signed.PublicKey.ToArray()))
        {
            await sites.FlagAsync(installation.Id, FlagKind.CheckInWithOtherKey, new { checkIn.LicenceId, checkIn.Version }, ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Problems.CheckInRefused;
        }

        // Whoever recorded a check-in cannot send it again.
        if (sentAt <= installation.LastSentAt)
        {
            return Problems.CheckInRefused;
        }

        var licences = await db.Licences.AsNoTracking().Where(l => l.InstallationId == installation.Id).OrderByDescending(l => l.Version).ToListAsync(ct);
        if (!licences.Any(l => l.LicenceId == checkIn.LicenceId && l.Version == checkIn.Version))
        {
            return Problems.CheckInRefused;
        }

        var before = await db.CheckIns.Where(c => c.InstallationId == installation.Id).OrderByDescending(c => c.At).ThenByDescending(c => c.Id).ToListAsync(ct);
        if (before.Count(c => c.At > now.AddDays(-1)) >= MostInADay)
        {
            return Problems.TooManyRequests;
        }

        var entry = new CheckInEntry
        {
            InstallationId = installation.Id,
            At = now,
            LicenceId = checkIn.LicenceId,
            Version = checkIn.Version,
            Usage = JsonSerializer.Serialize(checkIn.Usage, JsonSerializerOptions.Web),
            Address = address,
        };
        db.CheckIns.Add(entry);
        db.CheckIns.RemoveRange(before.Skip(Kept - 1));
        (installation.LastCheckInAt, installation.LastSentAt) = (now, sentAt);
        await FlagTooOftenAsync([entry, .. before], ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var current = licences[0];
        return answers.Sign(new CheckInAnswer(checkIn.InstallationId, checkIn.LicenceId, checkIn.Version, checkIn.SentAt, checkIn.Nonce,
            current.RevokedAt is null && (current.LicenceId, current.Version) != (checkIn.LicenceId, checkIn.Version) ? current.Document : null,
            current.RevokedAt is not null,
            installation.DuplicateSince is not null));
    }

    // A copied machine has the same key and checks in daily too. One site comes sooner only when it did not get an answer.
    private async Task FlagTooOftenAsync(List<CheckInEntry> newestFirst, CancellationToken ct)
    {
        var id = newestFirst[0].InstallationId;
        var closed = await db.Flags.Where(f => f.InstallationId == id && f.Kind == FlagKind.CheckInsTooOften).MaxAsync(f => f.ClosedAt, ct);
        var since = newestFirst[0].At.AddDays(-7);
        since = closed > since ? closed.Value : since;
        var times = newestFirst.Where(c => c.At > since && c.LicenceId == newestFirst[0].LicenceId).Select(c => c.At).ToList();
        var tooSoon = times.Zip(times.Skip(1), (later, earlier) => (At: later, After: later - earlier)).Where(pair => pair.After < _tooSoon).ToList();
        if (tooSoon.Count >= TooSoonInAWeek)
        {
            await sites.FlagAsync(id, FlagKind.CheckInsTooOften, new { checkIns = tooSoon.Select(pair => new { pair.At, minutesAfterTheOneBefore = (int)pair.After.TotalMinutes }) }, ct);
        }
    }
}
