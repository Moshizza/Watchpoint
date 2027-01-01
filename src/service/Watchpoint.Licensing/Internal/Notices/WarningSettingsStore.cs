using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Internal.Notices;

/// <summary>The settings of the warnings and their version, 0 until somebody changes them.</summary>
internal sealed record VersionedWarnings(LicenceWarningSettings Settings, long Version);

/// <summary>
/// Keeps who is warned about the licence (spec LIC §10). Not in a draft: it must work on a restricted site and for somebody who holds <c>config.licence</c> alone,
/// and it changes nothing of the supervision. Every change holds at once and is audited.
/// </summary>
internal sealed class WarningSettingsStore(IDbContextFactory<LicensingDbContext> dbFactory, IAuditSink audit, TimeProvider time)
{
    private const int RowId = 1;

    public async Task<VersionedWarnings> GetAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return Read(await db.WarningSettings.AsNoTracking().FirstOrDefaultAsync(r => r.Id == RowId, ct).ConfigureAwait(false));
    }

    public async Task<Result<VersionedWarnings>> SaveAsync(LicenceWarningSettings settings, long? expected, UserId user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Problems(settings) is { Count: > 0 } problems)
        {
            return Error.Validation(LicensingErrors.WarningsInvalid, problems);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.WarningSettings.AsTracking().FirstOrDefaultAsync(r => r.Id == RowId, ct).ConfigureAwait(false);
        var before = Read(row);
        if (expected is { } version && version != before.Version)
        {
            return CommonErrors.VersionConflict(Text(version), Text(before.Version));
        }

        var clean = settings with
        {
            Recipients = [.. settings.Recipients.Distinct()],
            Webhooks = [.. settings.Webhooks.Distinct(StringComparer.Ordinal)],
            DaysBefore = [.. settings.DaysBefore.Distinct().OrderDescending()],
        };
        if (row is null)
        {
            row = new WarningSettingsRecord { Id = RowId };
            db.WarningSettings.Add(row);
        }

        row.Version = before.Version + 1;
        row.Document = JsonSerializer.Serialize(clean, LicensingJsonContext.Default.LicenceWarningSettings);
        row.UpdatedAt = time.GetUtcNow();
        row.UpdatedBy = user.Value;
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException) when (!ct.IsCancellationRequested)
        {
            // Somebody else saved at the same moment, and then their version is there; else the database has another problem.
            var now = await GetAsync(ct).ConfigureAwait(false);
            if (now.Version == before.Version)
            {
                throw;
            }

            return CommonErrors.VersionConflict(Text(before.Version), Text(now.Version));
        }

        // The ids of the people, no names or addresses.
        await audit.WriteAsync(new AuditRecord(new AuditAction("licence.warningsChanged"), AuditOutcome.Success, AuditActor.User(user.Value, user.ToString()), [],
            null, Change(before.Settings, clean), AuditSeverity.Sensitive), CancellationToken.None).ConfigureAwait(false);
        return new VersionedWarnings(clean, row.Version);
    }

    private static JsonElement Change(LicenceWarningSettings before, LicenceWarningSettings after)
    {
        using var document = JsonDocument.Parse($$"""
            {"before":{{JsonSerializer.Serialize(before, LicensingJsonContext.Default.LicenceWarningSettings)}},"after":{{JsonSerializer.Serialize(after, LicensingJsonContext.Default.LicenceWarningSettings)}}}
            """);
        return document.RootElement.Clone();
    }

    private static List<FieldError> Problems(LicenceWarningSettings settings)
    {
        // The body comes from outside: what is missing in it is null.
        var problems = new List<FieldError>();
        void Check(bool holds, string path)
        {
            if (!holds)
            {
                problems.Add(FieldError.Create(path, ErrorCode.FromTrusted(LicensingErrors.WarningsInvalid)));
            }
        }

        Check(settings.Recipients is { Count: <= LicenceWarningSettings.MaxRecipients } who && who.All(r => r is not null && Enum.IsDefined(r.Kind) && r.Id != Guid.Empty), "/recipients");
        Check(settings.Webhooks is { Count: <= LicenceWarningSettings.MaxWebhooks } hooks && hooks.All(h => h is { Length: > 0 and <= 100 }), "/webhooks");
        Check(settings.DaysBefore is { Count: > 0 and <= LicenceWarningSettings.MaxSteps } days && days.All(d => d is >= 1 and <= LicenceWarningSettings.MaxDaysBefore), "/daysBefore");
        Check(settings.Tell is not null, "/tell");
        return problems;
    }

    private static VersionedWarnings Read(WarningSettingsRecord? row) => row is null
        ? new VersionedWarnings(LicenceWarningSettings.Default, 0)
        : new VersionedWarnings(JsonSerializer.Deserialize(row.Document, LicensingJsonContext.Default.LicenceWarningSettings) ?? LicenceWarningSettings.Default, row.Version);

    private static string Text(long version) => version.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
