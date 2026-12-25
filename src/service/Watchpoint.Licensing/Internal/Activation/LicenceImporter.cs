using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;

namespace Watchpoint.Licensing.Internal.Activation;

/// <summary>What an import did.</summary>
/// <param name="LicenceId">The licence.</param>
/// <param name="Version">Its version.</param>
/// <param name="ClockReset">Whether the clock guard started again from the current time.</param>
internal sealed record ImportedLicence(string LicenceId, int Version, bool ClockReset);

/// <summary>
/// Imports a <c>.wplic</c> document (spec LIC §9). The text is untrusted. A refused document changes nothing; an accepted
/// one becomes the current licence and the previous ones are kept. Both are audited.
/// </summary>
internal sealed class LicenceImporter(
    IDbContextFactory<LicensingDbContext> dbFactory,
    LicenceValidator validator,
    ClockGuard clockGuard,
    TrustedKeys keys,
    IAuditSink audit,
    TimeProvider time,
    ILogger<LicenceImporter> logger) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Called right before and right after the licence row is stored, for tests.</summary>
    public Func<Task>? BeforeStore { get; set; }

    public Action? AfterStore { get; set; }

    private readonly record struct Source(UserId? User, Guid? Request)
    {
        public AuditActor Actor => User is { } user ? AuditActor.User(user.Value, user.ToString()) : AuditActor.System("licensing.portal");
    }

    public Task<Result<ImportedLicence>> ImportAsync(string content, UserId user, CancellationToken ct) =>
        ImportAsync(content, new Source(user, null), ct);

    /// <summary>A licence the portal sent: the same checks as a file, audited as the system with the request it answers.</summary>
    public Task<Result<ImportedLicence>> ImportFromPortalAsync(string content, Guid? request, CancellationToken ct) =>
        ImportAsync(content, new Source(null, request), ct);

    private async Task<Result<ImportedLicence>> ImportAsync(string content, Source source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await AcceptAsync(content, source, ct).ConfigureAwait(false);
            if (!result.TryGetValue(out _, out var refused))
            {
                await RecordAsync("licence.importRefused", AuditOutcome.Failure, source, new JsonObject { ["code"] = refused.Code.Value }, ct).ConfigureAwait(false);
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<Result<ImportedLicence>> AcceptAsync(string content, Source source, CancellationToken ct)
    {
        if (!LicenceDocument.Parse(content, keys).TryGetValue(out var document, out var error))
        {
            return error;
        }

        if (validator.CheckImport(document) is { } refused)
        {
            return refused;
        }

        var payload = document.Payload;
        DateTimeOffset? lastIssued = null;
        var reset = false;
        await using (var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var accepted = await db.Licences.AsTracking().ToListAsync(ct).ConfigureAwait(false);
            // An earlier version of a licence would bring back what a later one took away, also after another licence: every
            // accepted row counts, by its columns, whether or not its document still verifies.
            var highest = accepted.Where(r => r.LicenceId == payload.LicenceId).Select(r => r.Version).DefaultIfEmpty(payload.Version).Max();
            if (highest > payload.Version)
            {
                return Error.Create(ErrorKind.Conflict, LicensingErrors.Superseded, ("version", highest));
            }

            foreach (var row in accepted)
            {
                if (LicenceDocument.Parse(row.Document, keys).TryGetValue(out var earlier, out _))
                {
                    lastIssued = lastIssued is { } latest && latest > earlier.Payload.IssuedAt ? latest : earlier.Payload.IssuedAt;
                }
            }

            foreach (var row in accepted.Where(r => r.Current))
            {
                row.Current = false;
            }

            db.Licences.Add(new LicenceRecord
            {
                Id = Guid.CreateVersion7(),
                LicenceId = payload.LicenceId,
                Version = payload.Version,
                Document = content,
                ImportedAt = time.GetUtcNow(),
                ImportedBy = source.User?.Value,
                Current = true,
            });
            try
            {
                if (BeforeStore is { } pause)
                {
                    await pause().ConfigureAwait(false);
                }

                // Once the write is on its way the caller can no longer stop it, nor what has to follow it.
                await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (UniqueViolation.Is(ex))
            {
                return Error.Create(ErrorKind.Conflict, LicensingErrors.ImportConflict);
            }
        }

        AfterStore?.Invoke();

        // A valid licence ends what was found tampered with.
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            await Findings.ClearTamperedAsync(db, time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LicensingLog.ValidationFailed(logger, ex);
        }

        // A clock that jumped ahead and was corrected: a licence newer than every one accepted, issued by now, proves the time.
        if ((lastIssued is null || payload.IssuedAt > lastIssued) && payload.IssuedAt <= time.GetUtcNow())
        {
            try
            {
                reset = await clockGuard.ResetAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LicensingLog.ValidationFailed(logger, ex);
            }
        }

        await RecordAsync("licence.activated", AuditOutcome.Success, source,
            new JsonObject { ["licenceId"] = payload.LicenceId, ["version"] = payload.Version, ["clockReset"] = reset }, CancellationToken.None).ConfigureAwait(false);
        LicensingLog.LicenceImported(logger, payload.LicenceId, payload.Version, source.User?.Value ?? Guid.Empty);

        // The licence is stored; an evaluation that fails now is repeated by the scheduler.
        try
        {
            await validator.ValidateAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LicensingLog.ValidationFailed(logger, ex);
        }

        return new ImportedLicence(payload.LicenceId, payload.Version, reset);
    }

    private async Task RecordAsync(string action, AuditOutcome outcome, Source source, JsonObject details, CancellationToken ct)
    {
        if (source.Request is { } request)
        {
            details["requestId"] = request;
        }

        await audit.WriteAsync(new AuditRecord(new AuditAction(action), outcome, source.Actor, [], null, Element(details), AuditSeverity.Sensitive), ct)
            .ConfigureAwait(false);
    }

    private static JsonElement Element(JsonObject details)
    {
        using var document = JsonDocument.Parse(details.ToJsonString());
        return document.RootElement.Clone();
    }
}
