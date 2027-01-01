using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Activation;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;

namespace Watchpoint.Licensing.Internal.Portal;

/// <summary>
/// The daily check-in of an online-validated licence (spec LIC §9). A check-in the portal flags (revoked, duplicate) is
/// not a successful one: the site has the same 30 days as one that cannot reach the portal.
/// </summary>
internal sealed class CheckInService(IDbContextFactory<LicensingDbContext> dbFactory, PortalClient portal, InstallationKey key,
    InstallationIdProvider installation, UsageCalculator usage, LicenceImporter importer, TrustedKeys keys, IAuditSink audit,
    TimeProvider time, LicenceRecords records)
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    public static readonly TimeSpan Retry = TimeSpan.FromHours(1);
    public static readonly TimeSpan RetryCeiling = TimeSpan.FromHours(6);

    /// <summary>How long a check-in that is on its way when the node stops may still take.</summary>
    public static readonly TimeSpan SendAfterStop = TimeSpan.FromSeconds(5);

    /// <summary>How long the note of it may take after that.</summary>
    public static readonly TimeSpan NoteAfterStop = TimeSpan.FromSeconds(2);

    public async Task RunDueAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var current = await db.Licences.Where(l => l.Current).Select(l => l.Document).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (current is null || !LicenceDocument.Parse(current, keys).TryGetValue(out var document, out _)
            || document.Payload.Type != LicenceType.OnlineValidated)
        {
            return;
        }

        var row = await db.CheckIns.AsTracking().FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        if (row is not null && !Backoff.IsDue(row.NextAt, now, Interval) && row.LicenceId == document.Payload.LicenceId)
        {
            return;
        }

        if (row is null)
        {
            row = new CheckInRecord { Id = 1 };
            db.CheckIns.Add(row);
        }

        if (row.LicenceId != document.Payload.LicenceId)
        {
            (row.LicenceId, row.LastSuccessAt, row.Failures, row.Flag) = (document.Payload.LicenceId, null, 0, null);
        }

        var body = await key.SignCheckInAsync(await BodyAsync(document.Payload, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

        // From here on the portal may have it: the node that stops hears the answer and saves it, so that it does not go out twice.
        ct.ThrowIfCancellationRequested();
        using var sending = new OutlastingToken(SendAfterStop, time, ct);
        using var noting = new OutlastingToken(SendAfterStop + NoteAfterStop, time, ct);
        var answer = body is null ? null : (Kernel.Results.Result<PortalCheckIn>?)await portal.CheckInAsync(body, sending.Token).ConfigureAwait(false);
        var flag = answer is { IsSuccess: true } a ? a.Value.Revoked ? "revoked" : a.Value.Duplicate ? "duplicate" : null : row.Flag;
        var accepted = answer is { IsSuccess: true } && flag is null;
        if (flag is not null && flag != row.Flag)
        {
            using var details = JsonDocument.Parse(new JsonObject { ["licenceId"] = row.LicenceId, ["flag"] = flag }.ToJsonString());
            await audit.WriteAsync(new AuditRecord(new AuditAction("licence.checkInFlagged"), AuditOutcome.Failure,
                AuditActor.System("licensing.portal"), [], null, details.RootElement.Clone(), AuditSeverity.Sensitive), noting.Token).ConfigureAwait(false);
        }

        row.Flag = flag;
        row.Failures = accepted ? 0 : row.Failures + 1;
        row.NextAt = now + (accepted ? Backoff.After(Interval, 0, Interval) : Backoff.After(Retry, row.Failures - 1, RetryCeiling));
        if (accepted)
        {
            // The portal accepts only a time that is right.
            row.LastSuccessAt = await records.CheckedInAsync(noting.Token).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(noting.Token).ConfigureAwait(false);

        // A newer licence in the answer (renewal, modification) is imported like a file.
        if (answer is { IsSuccess: true } given && given.Value.Licence is { } licence && LicenceDocument.Parse(licence, keys).TryGetValue(out var offered, out _)
            && (offered.Payload.LicenceId, offered.Payload.Version) != (document.Payload.LicenceId, document.Payload.Version))
        {
            await importer.ImportFromPortalAsync(licence, null, noting.Token).ConfigureAwait(false);
        }
    }

    // Exactly the fields of spec LIC §9.
    private async Task<JsonObject> BodyAsync(LicencePayload licence, CancellationToken ct)
    {
        var used = await usage.ComputeAsync(ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["installationId"] = installation.Current,
            ["licenceId"] = licence.LicenceId,
            ["version"] = licence.Version,
            ["sentAt"] = time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["usage"] = new JsonObject
            {
                ["deviceUnits"] = used.DeviceUnits,
                ["desktopSeats"] = used.DesktopSeats,
                ["webSeats"] = used.WebSeats,
                ["mobileUsers"] = used.MobileUsers,
                ["nodes"] = used.Nodes,
                ["remoteHosts"] = used.RemoteHosts,
                ["features"] = new JsonArray([.. used.Features.Order(StringComparer.Ordinal).Select(f => (JsonNode)f)]),
            },
        };
    }
}
