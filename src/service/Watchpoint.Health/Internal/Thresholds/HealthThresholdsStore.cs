using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Audit.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.History;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Health.Internal.Thresholds;

/// <summary>A version of the thresholds document.</summary>
/// <param name="Document">The overrides of the defaults.</param>
/// <param name="Version">The version (0 while the defaults apply).</param>
internal sealed record VersionedThresholds(HealthThresholds Document, long Version);

/// <summary>
/// The site's <c>system.healthThresholds</c> document (spec HLT §5): the overrides of the default thresholds, kept in
/// <c>wp_health.settings</c>, validated, versioned and audited; <see cref="Current"/> feeds the evaluator.
/// </summary>
internal sealed class HealthThresholdsStore(IDbContextFactory<HealthDbContext> factory, IAuditSink audit, TimeProvider time)
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { Converters = { new CamelCaseEnumConverter<ThresholdDirection>() } };

    private readonly Lock _applying = new();
    private VersionedThresholds _latest = new(HealthThresholds.Empty, 0);
    private ThresholdSet _current = ThresholdSet.Defaults;

    /// <summary>Gets the thresholds the evaluator applies.</summary>
    public ThresholdSet Current => Volatile.Read(ref _current);

    /// <summary>Gets the last loaded or saved document.</summary>
    public VersionedThresholds Latest => Volatile.Read(ref _latest);

    /// <summary>Reads the document from storage (at start-up, and after another node saved it).</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The document.</returns>
    public async Task<VersionedThresholds> LoadAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Settings.AsNoTracking().SingleOrDefaultAsync(s => s.Key == HealthThresholds.DocumentKey, ct).ConfigureAwait(false);
        var loaded = row is null ? new VersionedThresholds(HealthThresholds.Empty, 0) : new VersionedThresholds(Parse(row.Value), row.Version);
        Apply(loaded);
        return loaded;
    }

    /// <summary>Replaces the document.</summary>
    /// <param name="document">The new overrides.</param>
    /// <param name="expectedVersion">The version the caller edited (<c>If-Match</c>), or null to skip the check.</param>
    /// <param name="user">The administrator.</param>
    /// <param name="displayName">Their display name, for the audit.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The saved document, <c>health.thresholds.invalid</c> or a version conflict.</returns>
    public async Task<Result<VersionedThresholds>> SaveAsync(HealthThresholds document, long? expectedVersion, Guid user, string displayName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        var valid = ThresholdSet.Validate(document);
        if (!valid.IsSuccess)
        {
            return valid.Error;
        }

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Settings.AsTracking().SingleOrDefaultAsync(s => s.Key == HealthThresholds.DocumentKey, ct).ConfigureAwait(false);
        var before = row is null ? HealthThresholds.Empty : Parse(row.Value);
        var version = row?.Version ?? 0;
        if (expectedVersion is { } expected && expected != version)
        {
            return CommonErrors.VersionConflict(HttpEtag(expected), HttpEtag(version));
        }

        if (row is null)
        {
            row = new HealthSettingRecord { Key = HealthThresholds.DocumentKey };
            db.Settings.Add(row);
        }

        row.Value = JsonSerializer.Serialize(document, _json);
        row.Version = version + 1;
        row.UpdatedAt = time.GetUtcNow();
        row.UpdatedBy = user;
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // Another administrator saved meanwhile (concurrency token or primary key).
            return CommonErrors.VersionConflict(HttpEtag(version), "unknown");
        }

        var saved = new VersionedThresholds(document, row.Version);
        Apply(saved);
        await audit.WriteAsync(new AuditRecord(new AuditAction("health.thresholdsChanged"), AuditOutcome.Success, AuditActor.User(user, displayName),
            [new AuditObjectRef("health.thresholds", null, HealthThresholds.DocumentKey)], null,
            JsonSerializer.SerializeToElement(new { before, after = document, version = saved.Version }, _json)), ct).ConfigureAwait(false);
        return saved;
    }

    private static string HttpEtag(long version) => version.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static HealthThresholds Parse(string json) => JsonSerializer.Deserialize<HealthThresholds>(json, _json) ?? HealthThresholds.Empty;

    private void Apply(VersionedThresholds document)
    {
        lock (_applying)
        {
            // A read that began before this node saved does not bring the older document back.
            if (document.Version < _latest.Version)
            {
                return;
            }

            Volatile.Write(ref _latest, document);
            Volatile.Write(ref _current, ThresholdSet.From(document.Document));
        }
    }
}
