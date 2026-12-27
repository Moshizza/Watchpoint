using System.Runtime.CompilerServices;
using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Actions;
using Watchpoint.Alarms.Internal.Procedures;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Configuration;

/// <summary>
/// What the alarm object types share (spec CFG §4): module <c>Alarms</c>, permissions <c>config.alarms.view</c>/<c>edit</c> and
/// <c>config.publish</c>, no JSON schema (the module's own checks validate). References (procedure, rule, scope) are checked by CFG.
/// </summary>
/// <param name="type">The type name.</param>
internal abstract class AlarmObjectType(string type) : IConfigurableObjectType
{
    /// <inheritdoc />
    public string Type => type;

    /// <inheritdoc />
    public string Module => AlarmDocuments.Module;

    /// <inheritdoc />
    public virtual bool SupportsSoftLock => false;

    /// <inheritdoc />
    public bool Tabular => false;

    /// <inheritdoc />
    public virtual string? ImportMatchKey => null;

    /// <inheritdoc />
    public JsonElement? Schema => null;

    /// <inheritdoc />
    public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted(access switch
    {
        ConfigAccess.View => AlarmPermissions.ConfigView,
        ConfigAccess.Edit => AlarmPermissions.ConfigEdit,
        _ => "config.publish",
    });

    /// <inheritdoc />
    public abstract Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct);

    /// <inheritdoc />
    public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        var take = query?.Take ?? int.MaxValue;
        foreach (var document in Documents().Take(take))
        {
            ct.ThrowIfCancellationRequested();
            yield return document;
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Operation == EntryOperation.Delete)
        {
            return ValueTask.FromResult<IReadOnlyList<Problem>>(DeleteProblems(entry));
        }

        if (entry.Content is not { } content)
        {
            return ValueTask.FromResult<IReadOnlyList<Problem>>([Invalid("missing")]);
        }

        try
        {
            return ValueTask.FromResult(Check(entry, content, draft));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return ValueTask.FromResult<IReadOnlyList<Problem>>([Invalid("content_invalid")]);
        }
    }

    /// <inheritdoc />
    public abstract IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content);

    /// <inheritdoc />
    public virtual ValueTask<bool> RequiresStepUpAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) => ValueTask.FromResult(false);

    /// <summary>A problem of the entry.</summary>
    /// <param name="code">The code.</param>
    /// <param name="path">The JSON pointer.</param>
    /// <param name="args">The arguments.</param>
    /// <returns>The problem.</returns>
    protected static Problem Error(string code, string? path, IReadOnlyDictionary<string, object?>? args = null) =>
        new(ProblemSeverity.Error, code, args ?? new Dictionary<string, object?>(), null, path, []);

    /// <summary>The live documents.</summary>
    /// <returns>The documents.</returns>
    protected abstract IEnumerable<ConfigDocument> Documents();

    /// <summary>The module's checks of a created or updated document.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="content">Its document.</param>
    /// <param name="draft">The draft.</param>
    /// <returns>The problems.</returns>
    protected abstract IReadOnlyList<Problem> Check(DraftEntry entry, JsonElement content, IDraftView draft);

    /// <summary>The problems of a delete (none by default: CFG refuses deleting what live objects refer to).</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The problems.</returns>
    protected virtual IReadOnlyList<Problem> DeleteProblems(DraftEntry entry) => [];

    /// <summary>The problems of the rule checks, except the unknown procedure, which CFG checks against the draft.</summary>
    /// <param name="problems">The rule problems.</param>
    /// <returns>The configuration problems.</returns>
    protected static IReadOnlyList<Problem> FromRule(IEnumerable<(string Code, string Path, IReadOnlyDictionary<string, object?> Args)> problems) =>
        [.. problems.Where(p => p.Code != AlarmErrors.RuleProcedureUnknown)
            .Select(p => Error(p.Code, p.Path, p.Args) is var problem && p.Code == AlarmErrors.RuleAttributesUnchecked ? problem with { Severity = ProblemSeverity.Warning } : problem)];

    /// <summary>The problems with automations. One that is gone is a missing reference, which CFG reports; what a rollback brings back may not fit any more, but nobody gets a right by it.</summary>
    /// <param name="errors">The problems.</param>
    /// <param name="draft">The draft.</param>
    /// <returns>The configuration problems.</returns>
    protected static IEnumerable<Problem> FromAutomations(IEnumerable<FieldError> errors, IDraftView draft) => errors.Where(e => e.Code.Value != "aut.automation.not_found")
        .Select(e => Error(e.Code.Value, e.Path, e.Args) is var problem && draft.IsRollback && e.Code.Value != AlarmErrors.ActionAutomationForbidden
            ? problem with { Severity = ProblemSeverity.Warning } : problem);

    private static Problem Invalid(string reason) => Error(ConfigurationErrors.EntryInvalid, null, new Dictionary<string, object?> { ["reason"] = reason });
}

/// <summary>The <c>alarms.rule</c> type: the rules of <see cref="AlarmRuleService"/>, checked by the rule compiler.</summary>
/// <param name="rules">The rules.</param>
/// <param name="automations">The automations its actions start.</param>
internal sealed class AlarmRuleObjectType(AlarmRuleService rules, RuleAutomations automations) : AlarmObjectType(AlarmDocuments.RuleType)
{
    /// <inheritdoc />
    public override string? ImportMatchKey => "/key";

    /// <inheritdoc />
    public override Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(rules.Get(AlarmRuleId.From(id)).TryGetValue(out var rule, out _) ? AlarmDocuments.Of(rule) : null);

    /// <inheritdoc />
    public override IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => AlarmDocuments.RuleReferences(content);

    /// <inheritdoc />
    protected override IEnumerable<ConfigDocument> Documents() => rules.List().Select(AlarmDocuments.Of);

    /// <inheritdoc />
    protected override IReadOnlyList<Problem> Check(DraftEntry entry, JsonElement content, IDraftView draft) =>
        [.. FromRule(rules.Validate(AlarmDocuments.ReadRule(entry.Ref.Id, entry.BaseVersion ?? 0, content), draft.Entries, draft.IsRollback).Problems.Select(p => (p.Code, p.Path, p.Args))),
            .. FromAutomations(automations.Check(AlarmDocuments.ReadRule(entry.Ref.Id, entry.BaseVersion ?? 0, content), draft.Actor, draft).Problems, draft)];

    /// <inheritdoc />
    public override ValueTask<bool> RequiresStepUpAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(draft);
        return ValueTask.FromResult(entry.Operation != EntryOperation.Delete && entry.Content is { } content
            && automations.Check(AlarmDocuments.ReadRule(entry.Ref.Id, entry.BaseVersion ?? 0, content), draft.Actor, draft).NeedsProof);
    }
}

/// <summary>The <c>alarms.override</c> type: the rule overrides of <see cref="AlarmRuleService"/>.</summary>
/// <param name="rules">The rules.</param>
internal sealed class AlarmOverrideObjectType(AlarmRuleService rules) : AlarmObjectType(AlarmDocuments.OverrideType)
{
    /// <inheritdoc />
    public override Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(rules.Overrides().FirstOrDefault(o => o.Id == id) is { } value ? AlarmDocuments.Of(value) : null);

    /// <inheritdoc />
    public override IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => AlarmDocuments.OverrideReferences(content);

    /// <inheritdoc />
    protected override IEnumerable<ConfigDocument> Documents() => rules.Overrides().OrderBy(o => o.Id).Select(AlarmDocuments.Of);

    /// <inheritdoc />
    protected override IReadOnlyList<Problem> Check(DraftEntry entry, JsonElement content, IDraftView draft) =>
        FromRule(rules.CheckOverride(AlarmDocuments.ReadOverride(entry.Ref.Id, entry.BaseVersion ?? 0, content)).Select(p => (p.Code, p.Path, p.Args)));
}

/// <summary>The <c>alarms.procedure</c> type: the procedures of <see cref="ProcedureService"/> (large documents: soft locks).</summary>
/// <param name="procedures">The procedures.</param>
/// <param name="automations">The automations its steps start.</param>
internal sealed class AlarmProcedureObjectType(ProcedureService procedures, RuleAutomations automations) : AlarmObjectType(AlarmDocuments.ProcedureType)
{
    /// <inheritdoc />
    public override bool SupportsSoftLock => true;

    /// <inheritdoc />
    public override Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(procedures.Current(ProcedureId.From(id)) is { } procedure ? AlarmDocuments.Of(procedure) : null);

    /// <inheritdoc />
    public override IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => AlarmDocuments.ProcedureReferences(content);

    /// <inheritdoc />
    protected override IEnumerable<ConfigDocument> Documents() => procedures.List().Select(AlarmDocuments.Of);

    /// <inheritdoc />
    protected override IReadOnlyList<Problem> Check(DraftEntry entry, JsonElement content, IDraftView draft) =>
        [.. ProcedureRules.Validate(AlarmDocuments.ReadProcedure(entry.Ref.Id, entry.BaseVersion ?? 0, content)).Select(e => Error(e.Code.Value, e.Path, e.Args)),
            .. FromAutomations(automations.Check(AlarmDocuments.ReadProcedure(entry.Ref.Id, entry.BaseVersion ?? 0, content), draft), draft)];
}

/// <summary>The <c>alarms.settings</c> type: one document of the site, the priority bands; it is updated, never created or deleted.</summary>
/// <param name="bands">The bands.</param>
internal sealed class AlarmSettingsObjectType(PriorityBands bands) : AlarmObjectType(AlarmDocuments.SettingsType)
{
    /// <inheritdoc />
    public override Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(id == AlarmDocuments.SettingsId ? AlarmDocuments.Settings(bands.Bands, bands.Version) : null);

    /// <inheritdoc />
    public override IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];

    /// <inheritdoc />
    protected override IEnumerable<ConfigDocument> Documents() => [AlarmDocuments.Settings(bands.Bands, bands.Version)];

    /// <inheritdoc />
    protected override IReadOnlyList<Problem> Check(DraftEntry entry, JsonElement content, IDraftView draft)
    {
        if (entry.Operation != EntryOperation.Update || entry.Ref.Id != AlarmDocuments.SettingsId)
        {
            return [NotSupported(entry)];
        }

        return AlarmDocuments.ReadBands(content) is null
            ? [Error(CommonErrorCodes.ValueInvalidFormat.Value, "/priorityBands", new Dictionary<string, object?> { ["expected"] = "bands covering 1 to 1000" })]
            : [];
    }

    /// <inheritdoc />
    protected override IReadOnlyList<Problem> DeleteProblems(DraftEntry entry) => [NotSupported(entry)];

    private static Problem NotSupported(DraftEntry entry) => Error(ConfigurationErrors.PublishNotSupported, null, new Dictionary<string, object?>
    {
        ["type"] = AlarmDocuments.SettingsType,
        ["module"] = AlarmDocuments.Module,
        ["operation"] = entry.Operation.ToString().ToLowerInvariant(),
    });
}
