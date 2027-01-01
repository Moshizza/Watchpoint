using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Activation;
using Watchpoint.Licensing.Internal.Notices;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Internal.Portal;

/// <summary>
/// Requests sent online (spec LIC §8): the very text the user previewed is sent, and an answer is taken only for a
/// request this site sent and that is still open.
/// </summary>
internal sealed class OnlineRequests(IDbContextFactory<LicensingDbContext> dbFactory, PortalClient portal, InstallationKey key,
    LicenceImporter importer, IAuditSink audit, TimeProvider time)
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan PollCeiling = TimeSpan.FromHours(4);

    /// <summary>Calls take up to 30 s each, and the node holds the portal's lease meanwhile.</summary>
    public const int PollsPerTick = 3;

    public bool Available => portal.Configured;

    public async Task<Result> SubmitAsync(Guid id, string? sha256, UserId user, CancellationToken ct)
    {
        if (!portal.Configured)
        {
            return Error.Create(ErrorKind.Unprocessable, LicensingErrors.PortalNotConfigured);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Requests.AsTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        if (row is null)
        {
            return Error.Create(ErrorKind.NotFound, LicensingErrors.RequestNotFound);
        }

        if (!string.Equals(row.Sha256, sha256, StringComparison.Ordinal))
        {
            return Error.Create(ErrorKind.Conflict, LicensingErrors.RequestChanged);
        }

        if (row.Status is not (LicenceRequests.Prepared or LicenceRequests.Saved))
        {
            return Error.Create(ErrorKind.Conflict, LicensingErrors.RequestNotOpen);
        }

        var file = await key.SignFileAsync(row.Document, user, ct).ConfigureAwait(false);
        if (!file.TryGetValue(out var signed, out var unsigned))
        {
            return unsigned;
        }

        // Audited before it leaves: a portal that takes it and does not answer still has it.
        await audit.WriteAsync(new AuditRecord(new AuditAction("licence.requested"), AuditOutcome.Success,
            AuditActor.User(user.Value, user.ToString()), [], null,
            LicenceRequests.Element(new JsonObject { ["requestId"] = row.Id, ["kind"] = row.Kind, ["sha256"] = row.Sha256, ["mode"] = "online" }),
            AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        // From here on the portal may have it, whatever comes back: it is no preview any more and is never removed.
        await db.Requests.Where(r => r.Id == id && r.Status == LicenceRequests.Prepared)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Status, LicenceRequests.Saved), ct).ConfigureAwait(false);
        var sent = await portal.SubmitAsync(id, signed, ct).ConfigureAwait(false);
        if (!sent.IsSuccess)
        {
            return sent;
        }

        DateTimeOffset? next = time.GetUtcNow() + Backoff.After(PollInterval, 0, PollCeiling);
        await db.Requests.Where(r => r.Id == id && r.Status == LicenceRequests.Saved).ExecuteUpdateAsync(
            set => set.SetProperty(r => r.Status, LicenceRequests.Submitted).SetProperty(r => r.NextPollAt, next).SetProperty(r => r.Failures, 0),
            CancellationToken.None).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>Ends the waiting for a request the portal never answers: it is asked about no more.</summary>
    public async Task<Result> StopWaitingAsync(Guid id, UserId user, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Requests.AsTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        if (row is null)
        {
            return Error.Create(ErrorKind.NotFound, LicensingErrors.RequestNotFound);
        }

        if (row.Status != LicenceRequests.Submitted)
        {
            return Error.Create(ErrorKind.Conflict, LicensingErrors.RequestNotOpen);
        }

        row.Status = LicenceRequests.Abandoned;
        row.NextPollAt = null;
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Answered at this moment: there is nothing left to wait for.
            return Error.Create(ErrorKind.Conflict, LicensingErrors.RequestNotOpen);
        }

        await audit.WriteAsync(new AuditRecord(new AuditAction("licence.requestClosed"), AuditOutcome.Success,
            AuditActor.User(user.Value, user.ToString()), [], null, LicenceRequests.Element(new JsonObject { ["requestId"] = id }),
            AuditSeverity.Sensitive), CancellationToken.None).ConfigureAwait(false);
        return Result.Success();
    }

    public async Task PollDueAsync(CancellationToken ct)
    {
        List<Guid> due;
        await using (var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var now = time.GetUtcNow();
            var open = await db.Requests.Where(r => r.Status == LicenceRequests.Submitted).Select(r => new { r.Id, r.NextPollAt })
                .ToListAsync(ct).ConfigureAwait(false);
            due = [.. open.Where(r => Backoff.IsDue(r.NextPollAt, now, PollCeiling)).OrderBy(r => r.NextPollAt).Take(PollsPerTick).Select(r => r.Id)];
        }

        foreach (var id in due)
        {
            await PollAsync(id, ct).ConfigureAwait(false);
        }
    }

    private async Task PollAsync(Guid id, CancellationToken ct)
    {
        var answer = await portal.ReadAsync(id, ct).ConfigureAwait(false);
        var status = answer.IsSuccess ? answer.Value.Status : null;
        var message = answer.IsSuccess ? answer.Value.Message : null;
        if (status == "issued" && answer.Value.Licence is { } licence)
        {
            var imported = await importer.ImportFromPortalAsync(licence, id, ct).ConfigureAwait(false);
            (status, message) = imported.IsSuccess ? (LicenceRequests.Issued, message) : (LicenceRequests.Refused, imported.Error.Code.Value);
        }

        var final = status is LicenceRequests.Issued or LicenceRequests.Refused or LicenceRequests.Rejected or LicenceRequests.NeedsCorrection;
        while (true)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var row = await db.Requests.AsTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
            // An answer that has arrived wins over a wait that was ended while it was on its way; "no answer yet" does not.
            if (row is null || (row.Status != LicenceRequests.Submitted && !(final && row.Status == LicenceRequests.Abandoned)))
            {
                return;
            }

            if (final)
            {
                row.Status = status!;
                row.Message = message;
                row.NextPollAt = null;
                row.TellUntil = time.GetUtcNow() + LicenceNotifier.AnswerTime;
            }
            else
            {
                row.Failures = answer.IsSuccess ? 0 : row.Failures + 1;
                row.NextPollAt = time.GetUtcNow() + Backoff.After(PollInterval, row.Failures, PollCeiling);
            }

            try
            {
                // Written only if the status is still the one that was read (concurrency token).
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (DbUpdateConcurrencyException)
            {
                // Changed meanwhile: read it again.
            }
        }
    }
}
