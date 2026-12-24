using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Procedures;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Configuration;

/// <summary>
/// Applies the published <c>alarms.*</c> entries (spec CFG §4, §7.1): writes rules, overrides, procedure versions and the priority bands in
/// the publish transaction; the engine sees them after the commit. The rule and procedure write gates are held from the prepare to the
/// complete or abort, so a direct write cannot slip in between (versions are computed in the prepare).
/// </summary>
/// <param name="rules">The rules and overrides.</param>
/// <param name="procedures">The procedures.</param>
/// <param name="bands">The priority bands.</param>
/// <param name="writer">The transactional writer.</param>
/// <param name="store">The rule store (reload of the bands).</param>
/// <param name="templates">The template states: deleting the rule of a template dismisses it (ALM §4.4).</param>
internal sealed class AlarmConfigApplier(AlarmRuleService rules, ProcedureService procedures, PriorityBands bands, IAlarmConfigWriter writer, IAlarmRuleStore store,
    TemplateStates? templates = null) : IConfigApplier
{
    private readonly ConcurrentDictionary<ChangeSetId, Prepared> _prepared = new();

    /// <inheritdoc />
    public string Module => AlarmDocuments.Module;

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);
        var procedureLease = await procedures.LockAsync(ct).ConfigureAwait(false);
        IDisposable? ruleLease = null;
        IDisposable? calendarLease = null;
        var kept = false;
        try
        {
            ruleLease = await rules.LockAsync(ct).ConfigureAwait(false);
            if (!Build(entries).TryGetValue(out var built, out var error))
            {
                return error;
            }

            if (!rules.UseCalendars(built.Write.Rules, context.Entries).TryGetValue(out calendarLease, out var gone))
            {
                return gone;
            }

            await writer.WriteAsync(built.Write, connection, transaction, ct).ConfigureAwait(false);
            _prepared[context.ChangeSet] = new Prepared(procedureLease, ruleLease, calendarLease, built.Write, built.Templates);
            kept = true;
            return built.Applied.ToList();
        }
        finally
        {
            if (!kept)
            {
                calendarLease?.Dispose();
                ruleLease?.Dispose();
                procedureLease.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!_prepared.TryRemove(context.ChangeSet, out var prepared))
        {
            return;
        }

        try
        {
            // Procedures first: the rules that name one compile only when it exists.
            procedures.ApplyCommitted(prepared.Write.Procedures, prepared.Write.DeletedProcedures);
            if (prepared.Write.Bands is { } written)
            {
                bands.TryLoad(written.Json);
                bands.SetVersion(written.Version);
            }

            rules.ApplyCommitted(prepared.Write.Rules, prepared.Write.DeletedRules, prepared.Write.Overrides, prepared.Write.DeletedOverrides);
        }
        finally
        {
            prepared.Release();
        }

        if (templates is not null)
        {
            foreach (var template in prepared.Templates)
            {
                await templates.DismissAsync(template, ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_prepared.TryRemove(context.ChangeSet, out var prepared))
        {
            prepared.Release();
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(objects);
        if (!objects.Any(o => o.Type.StartsWith("alarms.", StringComparison.Ordinal)))
        {
            return;
        }

        if (await store.GetSettingAsync(PriorityBands.SettingKey, ct).ConfigureAwait(false) is { } json)
        {
            bands.TryLoad(json);
        }

        if (await store.GetSettingAsync(PriorityBands.VersionKey, ct).ConfigureAwait(false) is { } version
            && long.TryParse(version, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            bands.SetVersion(number);
        }

        await procedures.LoadAsync(ct).ConfigureAwait(false);
        await rules.LoadAsync(ct).ConfigureAwait(false);
    }

    private static Error Invalid(DraftEntry entry, string reason) =>
        Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", reason), ("type", entry.Ref.Type), ("id", entry.Ref.Id));

    private static Error NotSupported(DraftEntry entry) => Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", entry.Ref.Type),
        ("module", AlarmDocuments.Module), ("operation", entry.Operation.ToString().ToLowerInvariant()));

    private Result<Built> Build(IReadOnlyList<DraftEntry> entries)
    {
        var b = new Builder();
        foreach (var entry in entries)
        {
            Result step;
            try
            {
                step = entry.Ref.Type switch
                {
                    AlarmDocuments.RuleType => Rule(entry, b),
                    AlarmDocuments.OverrideType => Override(entry, b),
                    AlarmDocuments.ProcedureType => Procedure(entry, b),
                    AlarmDocuments.SettingsType => Settings(entry, b),
                    _ => NotSupported(entry),
                };
            }
            catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                step = Invalid(entry, "content_invalid");
            }

            if (!step.IsSuccess)
            {
                return step.Error;
            }
        }

        var write = new AlarmConfigWrite(b.Rules, b.DeletedRules, b.Overrides, b.DeletedOverrides, b.Procedures, b.DeletedProcedures, b.Bands);
        return new Built(write, b.Applied, b.Templates);
    }

    private Result Rule(DraftEntry entry, Builder b)
    {
        var id = AlarmRuleId.From(entry.Ref.Id);
        var live = rules.Get(id).TryGetValue(out var r, out _) ? r : null;
        if (Missing(entry, live is null, AlarmErrors.RuleNotFound) is { } missing)
        {
            return missing;
        }

        if (entry.Operation == EntryOperation.Delete)
        {
            b.DeletedRules.Add(id);
            if (live!.TemplateKey is { } template)
            {
                b.Templates.Add(template);
            }

            b.Applied.Add(new AppliedEntry(entry.Ref, entry.Operation, 0, AlarmDocuments.Of(live).Content, null));
            return Result.Success();
        }

        var rule = AlarmDocuments.ReadRule(entry.Ref.Id, (live?.Version ?? 0) + 1, entry.Content!.Value);
        b.Rules.Add(rule);
        b.Applied.Add(new AppliedEntry(entry.Ref, entry.Operation, rule.Version, live is null ? null : AlarmDocuments.Of(live).Content, AlarmDocuments.Of(rule).Content));
        return Result.Success();
    }

    private Result Override(DraftEntry entry, Builder b)
    {
        var live = rules.Overrides().FirstOrDefault(o => o.Id == entry.Ref.Id);
        if (Missing(entry, live is null, AlarmErrors.OverrideNotFound) is { } missing)
        {
            return missing;
        }

        if (entry.Operation == EntryOperation.Delete)
        {
            b.DeletedOverrides.Add(entry.Ref.Id);
            b.Applied.Add(new AppliedEntry(entry.Ref, entry.Operation, 0, AlarmDocuments.Of(live!).Content, null));
            return Result.Success();
        }

        var value = AlarmDocuments.ReadOverride(entry.Ref.Id, (live?.Version ?? 0) + 1, entry.Content!.Value);
        b.Overrides.Add(value);
        b.Applied.Add(new AppliedEntry(entry.Ref, entry.Operation, value.Version, live is null ? null : AlarmDocuments.Of(live).Content, AlarmDocuments.Of(value).Content));
        return Result.Success();
    }

    private Result Procedure(DraftEntry entry, Builder b)
    {
        var id = ProcedureId.From(entry.Ref.Id);
        var live = procedures.Current(id);
        if (Missing(entry, live is null, AlarmErrors.ProcedureNotFound) is { } missing)
        {
            return missing;
        }

        if (entry.Operation == EntryOperation.Delete)
        {
            b.DeletedProcedures.Add(id);
            b.Applied.Add(new AppliedEntry(entry.Ref, entry.Operation, 0, AlarmDocuments.Of(live!).Content, null));
            return Result.Success();
        }

        if (entry.Operation == EntryOperation.Create && procedures.Version(id, 1) is not null)
        {
            return Invalid(entry, "id_taken");
        }

        var procedure = AlarmDocuments.ReadProcedure(entry.Ref.Id, (live?.Version ?? 0) + 1, entry.Content!.Value);
        if (ProcedureRules.Validate(procedure) is { Count: > 0 } errors)
        {
            return Error.Validation(AlarmErrors.ProcedureInvalid, errors);
        }

        b.Procedures.Add(procedure);
        b.Applied.Add(new AppliedEntry(entry.Ref, entry.Operation, procedure.Version, live is null ? null : AlarmDocuments.Of(live).Content,
            AlarmDocuments.Of(procedure).Content));
        return Result.Success();
    }

    private Result Settings(DraftEntry entry, Builder b)
    {
        if (entry.Operation != EntryOperation.Update || entry.Ref.Id != AlarmDocuments.SettingsId)
        {
            return NotSupported(entry);
        }

        if (AlarmDocuments.ReadBands(entry.Content!.Value) is not { } ordered)
        {
            return Invalid(entry, "bands_invalid");
        }

        var version = bands.Version + 1;
        var json = JsonSerializer.Serialize(ordered.ToList(), Lifecycle.AlarmJson.Info<List<PriorityBand>>());
        b.Bands = (json, version);
        b.Applied.Add(new AppliedEntry(entry.Ref, entry.Operation, version, AlarmDocuments.Settings(bands.Bands, bands.Version).Content,
            AlarmDocuments.Settings(ordered, version).Content));
        return Result.Success();
    }

    /// <summary>The refusal of an entry whose object exists (create) or does not (update, delete), or <see langword="null"/>.</summary>
    private static Error? Missing(DraftEntry entry, bool absent, string notFound) => entry.Operation switch
    {
        EntryOperation.Create when !absent => Invalid(entry, "id_taken"),
        EntryOperation.Update or EntryOperation.Delete when absent => Error.NotFound(notFound, ("id", entry.Ref.Id.ToString())),
        EntryOperation.Create or EntryOperation.Update or EntryOperation.Delete => null,
        _ => NotSupported(entry),
    };

    private sealed record Built(AlarmConfigWrite Write, IReadOnlyList<AppliedEntry> Applied, IReadOnlyList<string> Templates);

    private sealed class Builder
    {
        public List<AlarmRule> Rules { get; } = [];

        public List<AlarmRuleId> DeletedRules { get; } = [];

        public List<RuleOverride> Overrides { get; } = [];

        public List<Guid> DeletedOverrides { get; } = [];

        public List<Procedure> Procedures { get; } = [];

        public List<ProcedureId> DeletedProcedures { get; } = [];

        public (string Json, long Version)? Bands { get; set; }

        public List<AppliedEntry> Applied { get; } = [];

        public List<string> Templates { get; } = [];
    }

    private sealed record Prepared(IDisposable ProcedureLease, IDisposable RuleLease, IDisposable CalendarLease, AlarmConfigWrite Write, IReadOnlyList<string> Templates)
    {
        public void Release()
        {
            CalendarLease.Dispose();
            RuleLease.Dispose();
            ProcedureLease.Dispose();
        }
    }
}
