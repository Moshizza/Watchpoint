using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Storage;

/// <summary>The alarm configuration a publish or a direct write writes (spec CFG §7.1, STO §7.4): rules, overrides, procedure versions, bands, template states.</summary>
/// <param name="Rules">The rules created or replaced.</param>
/// <param name="DeletedRules">The rules deleted (with their overrides).</param>
/// <param name="Overrides">The overrides created or replaced.</param>
/// <param name="DeletedOverrides">The overrides deleted.</param>
/// <param name="Procedures">The new procedure versions.</param>
/// <param name="DeletedProcedures">The procedures deleted (their versions stay).</param>
/// <param name="Bands">The priority bands JSON and the settings version, or <see langword="null"/>.</param>
/// <param name="Templates">What changes in the states of the templates, by template key.</param>
internal sealed record AlarmConfigWrite(
    IReadOnlyList<AlarmRule> Rules,
    IReadOnlyList<AlarmRuleId> DeletedRules,
    IReadOnlyList<RuleOverride> Overrides,
    IReadOnlyList<Guid> DeletedOverrides,
    IReadOnlyList<Procedure> Procedures,
    IReadOnlyList<ProcedureId> DeletedProcedures,
    (string Json, long Version)? Bands,
    IReadOnlyDictionary<string, TemplateState> Templates)
{
    /// <summary>Gets a write of nothing.</summary>
    public static AlarmConfigWrite Nothing { get; } = new([], [], [], [], [], [], null, new Dictionary<string, TemplateState>());
}

/// <summary>Writes alarm configuration in the transaction of a publish (CFG §7.1) or of a direct write (STO §7.4).</summary>
internal interface IAlarmConfigWriter
{
    /// <summary>Writes the changes within the given transaction.</summary>
    /// <param name="write">The changes.</param>
    /// <param name="connection">The configuration database connection.</param>
    /// <param name="transaction">The publish transaction.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task WriteAsync(AlarmConfigWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct);
}

/// <summary>Writes through the plain stores, outside any transaction: hosts without storage, and unit tests.</summary>
/// <param name="rules">The rule store.</param>
/// <param name="procedures">The procedure store.</param>
internal sealed class StoreAlarmConfigWriter(IAlarmRuleStore rules, IProcedureStore procedures) : IAlarmConfigWriter
{
    /// <inheritdoc />
    public async Task WriteAsync(AlarmConfigWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        foreach (var id in write.DeletedOverrides)
        {
            await rules.DeleteOverrideAsync(id, ct).ConfigureAwait(false);
        }

        foreach (var id in write.DeletedRules)
        {
            await rules.DeleteRuleAsync(id, ct).ConfigureAwait(false);
        }

        foreach (var procedure in write.Procedures)
        {
            await procedures.SaveAsync(procedure, ct).ConfigureAwait(false);
        }

        foreach (var rule in write.Rules)
        {
            await rules.SaveRuleAsync(rule, ct).ConfigureAwait(false);
        }

        foreach (var value in write.Overrides)
        {
            await rules.SaveOverrideAsync(value, ct).ConfigureAwait(false);
        }

        foreach (var id in write.DeletedProcedures)
        {
            await procedures.DeleteAsync(id, ct).ConfigureAwait(false);
        }

        if (write.Bands is { } bands)
        {
            await rules.SetSettingAsync(Service.PriorityBands.SettingKey, bands.Json, ct).ConfigureAwait(false);
            await rules.SetSettingAsync(Service.PriorityBands.VersionKey, bands.Version.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        }

        if (write.Templates.Count > 0)
        {
            var stored = await rules.GetSettingAsync(TemplateStates.SettingKey, ct).ConfigureAwait(false);
            await rules.SetSettingAsync(TemplateStates.SettingKey, TemplateStates.Merge(stored, write.Templates), ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Writes in <c>wp_alarms</c> on the publish connection and transaction.</summary>
/// <param name="factory">The context factory.</param>
/// <param name="time">The clock.</param>
internal sealed class EfAlarmConfigWriter(IDbContextFactory<AlarmsDbContext> factory, TimeProvider time) : IAlarmConfigWriter
{
    /// <inheritdoc />
    public async Task WriteAsync(AlarmConfigWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        var now = time.GetUtcNow();

        // Deletes first: a rule created in the same publish may take the key of one it deletes.
        var overrides = write.DeletedOverrides.ToList();
        var rules = write.DeletedRules.Select(r => r.Value).ToList();
        if (overrides.Count > 0)
        {
            await db.Overrides.Where(o => overrides.Contains(o.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        if (rules.Count > 0)
        {
            await db.Overrides.Where(o => rules.Contains(o.RuleId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.Rules.Where(r => rules.Contains(r.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        foreach (var procedure in write.Procedures)
        {
            db.Procedures.Add(new ProcedureRecord
            {
                Id = procedure.Id.Value,
                Version = procedure.Version,
                Document = JsonSerializer.Serialize(procedure, AlarmJson.Info<Procedure>()),
                UpdatedAt = now,
            });
        }

        foreach (var rule in write.Rules)
        {
            var record = await db.Rules.AsTracking().FirstOrDefaultAsync(r => r.Id == rule.Id.Value, ct).ConfigureAwait(false);
            if (record is null)
            {
                record = new RuleRecord { Id = rule.Id.Value };
                db.Rules.Add(record);
            }

            record.Key = rule.Key;
            record.Version = rule.Version;
            record.Document = JsonSerializer.Serialize(rule, AlarmJson.Info<AlarmRule>());
            record.UpdatedAt = now;
        }

        foreach (var value in write.Overrides)
        {
            var record = await db.Overrides.AsTracking().FirstOrDefaultAsync(o => o.Id == value.Id, ct).ConfigureAwait(false);
            if (record is null)
            {
                record = new OverrideRecord { Id = value.Id };
                db.Overrides.Add(record);
            }

            record.RuleId = value.Rule.Value;
            record.Document = JsonSerializer.Serialize(value, AlarmJson.Info<RuleOverride>());
            record.UpdatedAt = now;
        }

        if (write.Bands is { } bands)
        {
            await SetAsync(db, Service.PriorityBands.SettingKey, bands.Json, ct).ConfigureAwait(false);
            await SetAsync(db, Service.PriorityBands.VersionKey, bands.Version.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        }

        if (write.Templates.Count > 0)
        {
            // One document for all templates: changed as it is stored, not as this node remembers it.
            var stored = await db.Settings.Where(s => s.Key == TemplateStates.SettingKey).Select(s => s.Document).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            await SetAsync(db, TemplateStates.SettingKey, TemplateStates.Merge(stored, write.Templates), ct).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var procedures = write.DeletedProcedures.Select(p => p.Value).ToList();
        if (procedures.Count > 0)
        {
            await db.Procedures.Where(p => procedures.Contains(p.Id)).ExecuteUpdateAsync(s => s.SetProperty(p => p.Deleted, true), ct).ConfigureAwait(false);
        }
    }

    private static async Task SetAsync(AlarmsDbContext db, string key, string json, CancellationToken ct)
    {
        var record = await db.Settings.AsTracking().FirstOrDefaultAsync(s => s.Key == key, ct).ConfigureAwait(false);
        if (record is null)
        {
            db.Settings.Add(new SettingRecord { Key = key, Document = json });
        }
        else
        {
            record.Document = json;
        }
    }
}
