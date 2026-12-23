using System.Collections.Immutable;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>A rule problem as data (code, JSON pointer, arguments).</summary>
/// <param name="Code">The code.</param>
/// <param name="Path">The JSON pointer.</param>
/// <param name="Args">The arguments.</param>
internal sealed record AlarmRuleProblem(string Code, string Path, IReadOnlyDictionary<string, object?> Args);

/// <summary>The outcome of checking a rule without saving it.</summary>
/// <param name="Valid">Whether it compiles without problems.</param>
/// <param name="Problems">The problems.</param>
internal sealed record AlarmRuleValidation(bool Valid, IReadOnlyList<AlarmRuleProblem> Problems);

/// <summary>Creates, changes and deletes rules and overrides, and keeps the rule index of the engine current (spec ALM §4, §8).</summary>
/// <param name="store">The store.</param>
/// <param name="compiler">The rule compiler.</param>
/// <param name="rules">The rules in force.</param>
/// <param name="overrideResolver">The override resolver of the engine.</param>
/// <param name="templates">The template states: deleting the rule of a template dismisses the template (ALM §4.4); <see langword="null"/> keeps none.</param>
internal sealed class AlarmRuleService(IAlarmRuleStore store, RuleCompiler compiler, RuleSet rules, OverrideResolver overrideResolver, TemplateStates? templates = null)
    : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Written under the gate, read by requests and the engine without it: immutable, replaced at every change.
    private volatile ImmutableDictionary<AlarmRuleId, AlarmRule> _all = ImmutableDictionary<AlarmRuleId, AlarmRule>.Empty;
    private volatile IReadOnlyList<RuleOverride> _overrides = [];

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>Loads every stored rule and override into the engine (start-up).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rules that did not compile (they stay stored, but do not run).</returns>
    public async Task<IReadOnlyList<(AlarmRuleId Rule, IReadOnlyList<AlarmRuleProblem> Problems)>> LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _all = (await store.ListRulesAsync(ct).ConfigureAwait(false)).ToImmutableDictionary(r => r.Id);
            _overrides = [.. await store.ListOverridesAsync(ct).ConfigureAwait(false)];
            return Rebuild();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Gets every rule.</summary>
    /// <returns>The rules, by key.</returns>
    public IReadOnlyList<AlarmRule> List() => [.. _all.Values.OrderBy(r => r.Key, StringComparer.Ordinal)];

    /// <summary>Gets a rule.</summary>
    /// <param name="id">The rule.</param>
    /// <returns>The rule, or <c>alarms.rule.not_found</c>.</returns>
    public Result<AlarmRule> Get(AlarmRuleId id) => _all.TryGetValue(id, out var r) ? r : Error.NotFound(AlarmErrors.RuleNotFound, ("id", id.ToString()));

    /// <summary>Gets the overrides.</summary>
    /// <returns>The overrides.</returns>
    public IReadOnlyList<RuleOverride> Overrides() => _overrides;

    /// <summary>The keys of the rules (and overrides, as <c>override:&lt;id&gt;</c>) that use a procedure.</summary>
    /// <param name="procedure">The procedure.</param>
    /// <returns>The keys.</returns>
    public IReadOnlyList<string> UsingProcedure(ProcedureId procedure) =>
        [.. _all.Values.Where(r => r.Procedure == procedure).Select(r => r.Key).Concat(_overrides.Where(o => o.Procedure == procedure).Select(o => "override:" + o.Id))];

    /// <summary>Checks a rule without saving it.</summary>
    /// <param name="rule">The rule.</param>
    /// <returns>The problems, if any.</returns>
    public AlarmRuleValidation Validate(AlarmRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var problems = compiler.Compile(rule, OtherKeys(rule)).Problems.Select(p => new AlarmRuleProblem(p.Code, p.Path, p.Args)).ToList();
        return new AlarmRuleValidation(problems.Count == 0, problems);
    }

    /// <summary>Creates a rule (a new id and version 1) or replaces one (version + 1).</summary>
    /// <param name="rule">The rule; its id is ignored when <paramref name="create"/>.</param>
    /// <param name="create">Create instead of replace.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The stored rule, or the reason it is refused.</returns>
    public async Task<Result<AlarmRule>> SaveAsync(AlarmRule rule, bool create, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rule);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            AlarmRule stored;
            if (create)
            {
                stored = rule with { Id = AlarmRuleId.New(), Version = 1 };
            }
            else if (_all.TryGetValue(rule.Id, out var existing))
            {
                stored = rule with { Version = existing.Version + 1 };
            }
            else
            {
                return Error.NotFound(AlarmErrors.RuleNotFound, ("id", rule.Id.ToString()));
            }

            var compiled = compiler.Compile(stored, OtherKeys(stored));
            if (compiled.Problems.Count > 0)
            {
                return Invalid(compiled.Problems);
            }

            await store.SaveRuleAsync(stored, ct).ConfigureAwait(false);
            _all = _all.SetItem(stored.Id, stored);
            Rebuild();
            return stored;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Deletes a rule, its overrides, and its place in the engine. Open alarms of the rule stay until closed. The template of a rule created from one
    /// is dismissed: it is never installed again.
    /// </summary>
    /// <param name="id">The rule.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    public async Task<Result> DeleteAsync(AlarmRuleId id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_all.TryGetValue(id, out var removed))
            {
                return Error.NotFound(AlarmErrors.RuleNotFound, ("id", id.ToString()));
            }

            _all = _all.Remove(id);
            await store.DeleteRuleAsync(id, ct).ConfigureAwait(false);
            if (removed.TemplateKey is { } template && templates is not null)
            {
                await templates.DismissAsync(template, ct).ConfigureAwait(false);
            }

            _overrides = [.. _overrides.Where(o => o.Rule != id)];
            Rebuild();
            return Result.Success();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Creates (new id) or replaces an override.</summary>
    /// <param name="value">The override.</param>
    /// <param name="create">Create instead of replace.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The stored override, or the reason it is refused.</returns>
    public async Task<Result<RuleOverride>> SaveOverrideAsync(RuleOverride value, bool create, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(value);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_all.ContainsKey(value.Rule))
            {
                return Error.NotFound(AlarmErrors.RuleNotFound, ("id", value.Rule.ToString()));
            }

            if (compiler.CheckOverride(value) is { Count: > 0 } problems)
            {
                return Error.Validation(AlarmErrors.OverrideInvalid,
                    [.. problems.Select(p => new FieldError(p.Path, ErrorCode.FromTrusted(p.Code), p.Args))]);
            }

            var existing = _overrides.FirstOrDefault(o => o.Id == value.Id);
            if (!create && existing is null)
            {
                return Error.NotFound(AlarmErrors.OverrideNotFound, ("id", value.Id.ToString()));
            }

            var stored = create ? value with { Id = Guid.CreateVersion7(), Version = 1 } : value with { Version = existing!.Version + 1 };
            await store.SaveOverrideAsync(stored, ct).ConfigureAwait(false);
            _overrides = [.. _overrides.Where(o => o.Id != stored.Id), stored];
            Rebuild();
            return stored;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Deletes an override.</summary>
    /// <param name="id">The override.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    public async Task<Result> DeleteOverrideAsync(Guid id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_overrides.Any(o => o.Id == id))
            {
                return Error.NotFound(AlarmErrors.OverrideNotFound, ("id", id.ToString()));
            }

            _overrides = [.. _overrides.Where(o => o.Id != id)];
            await store.DeleteOverrideAsync(id, ct).ConfigureAwait(false);
            Rebuild();
            return Result.Success();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Takes the write gate; the configuration applier holds it from its prepare to its complete or abort (CFG §7.1).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The lease; dispose it to release the gate.</returns>
    public Task<IDisposable> LockAsync(CancellationToken ct) => Configuration.GateLease.EnterAsync(_gate, ct);

    /// <summary>Checks an override without saving it.</summary>
    /// <param name="value">The override.</param>
    /// <returns>The problems, if any.</returns>
    public IReadOnlyList<RuleProblem> CheckOverride(RuleOverride value) => compiler.CheckOverride(value);

    /// <summary>
    /// Puts committed configuration changes in force (CFG §7.1, after the commit): rules and overrides saved or deleted (the overrides of a
    /// deleted rule go with it). The caller holds the gate (<see cref="LockAsync"/>).
    /// </summary>
    /// <param name="saved">The rules created or replaced.</param>
    /// <param name="deleted">The rules deleted.</param>
    /// <param name="savedOverrides">The overrides created or replaced.</param>
    /// <param name="deletedOverrides">The overrides deleted.</param>
    public void ApplyCommitted(IReadOnlyCollection<AlarmRule> saved, IReadOnlyCollection<AlarmRuleId> deleted, IReadOnlyCollection<RuleOverride> savedOverrides,
        IReadOnlyCollection<Guid> deletedOverrides)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(deleted);
        ArgumentNullException.ThrowIfNull(savedOverrides);
        ArgumentNullException.ThrowIfNull(deletedOverrides);
        _all = _all.RemoveRange(deleted).SetItems(saved.Select(r => KeyValuePair.Create(r.Id, r)));

        var replaced = savedOverrides.Select(o => o.Id).ToHashSet();
        _overrides = [.. _overrides.Where(o => !deleted.Contains(o.Rule) && !deletedOverrides.Contains(o.Id) && !replaced.Contains(o.Id)), .. savedOverrides];
        Rebuild();
    }

    private static Error Invalid(IReadOnlyList<RuleProblem> problems) =>
        Error.Validation(AlarmErrors.RuleInvalid, [.. problems.Select(p => new FieldError(p.Path, ErrorCode.FromTrusted(p.Code), p.Args))]);

    private HashSet<string> OtherKeys(AlarmRule rule) => [.. _all.Values.Where(r => r.Id != rule.Id).Select(r => r.Key)];

    private List<(AlarmRuleId, IReadOnlyList<AlarmRuleProblem>)> Rebuild()
    {
        var compiled = new List<CompiledRule>();
        var failed = new List<(AlarmRuleId, IReadOnlyList<AlarmRuleProblem>)>();

        // By key: the map has no order, and the order of the rules is the order in which one record raises their alarms.
        foreach (var rule in List())
        {
            var result = compiler.Compile(rule, OtherKeys(rule));
            if (result.Compiled is { } c && result.Problems.Count == 0)
            {
                compiled.Add(c);
            }
            else
            {
                failed.Add((rule.Id, [.. result.Problems.Select(p => new AlarmRuleProblem(p.Code, p.Path, p.Args))]));
            }
        }

        overrideResolver.SetOverrides(_overrides);
        rules.Replace(RuleIndex.Build(compiled), _all.Keys.ToHashSet());
        return failed;
    }
}
