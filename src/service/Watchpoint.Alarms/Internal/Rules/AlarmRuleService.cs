using System.Collections.Immutable;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>A stored rule with a problem: it does not run, or runs without some device types.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Problems">The problems.</param>
internal sealed record AlarmRuleFault(AlarmRuleId Rule, IReadOnlyList<AlarmRuleProblem> Problems);

/// <summary>A rule problem as data (code, JSON pointer, arguments).</summary>
/// <param name="Code">The code.</param>
/// <param name="Path">The JSON pointer.</param>
/// <param name="Args">The arguments.</param>
internal sealed record AlarmRuleProblem(string Code, string Path, IReadOnlyDictionary<string, object?> Args);

/// <summary>The outcome of checking a rule without saving it.</summary>
/// <param name="Valid">Whether it may be saved.</param>
/// <param name="Problems">The problems, also those that are no reason to refuse it.</param>
internal sealed record AlarmRuleValidation(bool Valid, IReadOnlyList<AlarmRuleProblem> Problems);

/// <summary>Creates, changes and deletes rules and overrides, and keeps the rule index of the engine current (spec ALM §4, §8).</summary>
/// <param name="store">The store.</param>
/// <param name="compiler">The rule compiler.</param>
/// <param name="rules">The rules in force.</param>
/// <param name="overrideResolver">The override resolver of the engine.</param>
/// <param name="templates">The template states: deleting the rule of a template dismisses the template (ALM §4.4); <see langword="null"/> keeps none.</param>
/// <param name="calendarUsage">The guard against a calendar that is deleted while a rule starts to use it; <see langword="null"/> without scheduling.</param>
/// <param name="writes">The direct writes; <see langword="null"/> writes to <paramref name="store"/> alone.</param>
/// <param name="draftEvents">The events that scripts declare once a draft is published; <see langword="null"/> without scripts.</param>
internal sealed class AlarmRuleService(IAlarmRuleStore store, RuleCompiler compiler, RuleSet rules, OverrideResolver overrideResolver, TemplateStates? templates = null,
    ICalendarUsage? calendarUsage = null, AlarmWrites? writes = null, IDraftEventKinds? draftEvents = null) : IDisposable
{
    private readonly AlarmWrites _writes = writes ?? AlarmWrites.Over(store, null);
    private Dictionary<AlarmRuleId, string> _placeTypes = [];
    private volatile IReadOnlyList<AlarmRuleFault> _faults = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Written under the gate, read by requests and the engine without it: immutable, replaced at every change.
    private volatile ImmutableDictionary<AlarmRuleId, AlarmRule> _all = ImmutableDictionary<AlarmRuleId, AlarmRule>.Empty;
    private volatile IReadOnlyList<RuleOverride> _overrides = [];

    // The calendars each stored rule names, and the rules that do not run because one of theirs does not exist.
    private volatile IReadOnlyList<(AlarmRule Rule, IReadOnlyList<string> Calendars)> _calendars = [];
    private volatile HashSet<AlarmRuleId> _withoutCalendar = [];
    private volatile HashSet<AlarmRuleId> _goingOn = [];

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>Loads every stored rule and override into the engine (start-up, and when another node changed them).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rules that did not compile (they stay stored, but do not run).</returns>
    public async Task<IReadOnlyList<(AlarmRuleId Rule, IReadOnlyList<AlarmRuleProblem> Problems)>> LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Both read before either is in force: a read that fails changes nothing.
            var stored = (await store.ListRulesAsync(ct).ConfigureAwait(false)).ToImmutableDictionary(r => r.Id);
            _overrides = [.. await store.ListOverridesAsync(ct).ConfigureAwait(false)];
            _all = stored;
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

    /// <summary>Gets the stored rules that name a calendar, with the calendars.</summary>
    /// <returns>The rules, by key.</returns>
    public IReadOnlyList<(AlarmRule Rule, IReadOnlyList<string> Calendars)> UsingCalendars() => _calendars;

    /// <summary>Gets the calendars a rule names, whether they exist or not.</summary>
    /// <param name="rule">The rule.</param>
    /// <returns>The calendar keys.</returns>
    public IReadOnlyList<string> CalendarsOf(AlarmRule rule) => compiler.Compile(rule).Calendars;

    /// <summary>Announces that rules are being saved (CFG §7.1): the calendars they name are not deleted until the lease is disposed.</summary>
    /// <param name="saved">The rules.</param>
    /// <param name="draft">The entries of the publish.</param>
    /// <returns>The lease, or <c>alarms.rule.calendar_unknown</c>.</returns>
    public Result<IDisposable> UseCalendars(IReadOnlyCollection<AlarmRule> saved, IReadOnlyCollection<DraftEntry> draft)
    {
        ArgumentNullException.ThrowIfNull(saved);
        return Use([.. saved.SelectMany(CalendarsOf)], draft);
    }

    /// <summary>Compiles the rules again when one that did not run for want of a calendar can run now (the calendar was created).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task CalendarsChangedAsync(CancellationToken ct)
    {
        if (_withoutCalendar.Count == 0)
        {
            return;
        }

        // Not in the calendar event itself: a publish raises it while it holds the gate.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Rebuild();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Compiles the rules again when one of them names an event of a script, and the scripts declare others than before.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task EventKindsChangedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_all.Values.Any(r => RuleEventKinds.Of(r.Trigger).Any(k => k.StartsWith(RuleEventKinds.ScriptPrefix, StringComparison.Ordinal))))
            {
                Rebuild();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Compiles the rules again when a device change gave a rule limited to places other types (spec ALM §4.2).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rules with a problem after it, or none when nothing changed.</returns>
    public async Task<IReadOnlyList<AlarmRuleFault>> PlacesChangedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _placeTypes.All(p => !_all.TryGetValue(p.Key, out var rule) || TypeKey(rule) == p.Value) ? [] : Faults(Rebuild());
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Gets the stored rules that do not run, run without some types or use attributes that do not fit.</summary>
    /// <returns>The rules with their problems.</returns>
    public IReadOnlyList<AlarmRuleFault> Faults() => _faults;

    /// <summary>Whether a rule with a problem goes on as it was before, until what it names is there (spec ALM §4.2).</summary>
    /// <param name="rule">The rule.</param>
    /// <returns><see langword="true"/> when an earlier version of it runs.</returns>
    public bool GoesOnAsBefore(AlarmRuleId rule) => _goingOn.Contains(rule);

    private static List<AlarmRuleFault> Faults(IEnumerable<(AlarmRuleId Rule, IReadOnlyList<AlarmRuleProblem> Problems)> failed) =>
        [.. failed.Select(f => new AlarmRuleFault(f.Rule, f.Problems))];

    private string TypeKey(AlarmRule rule) => string.Join(',', compiler.TypesInScope(rule.Scope).Select(t => t.Ref.Id.Value).Order(StringComparer.Ordinal));

    /// <summary>Checks a rule without saving it.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="draft">The draft the rule is part of, which may create or delete calendars.</param>
    /// <param name="isRollback">The rule is an earlier version of itself that comes back: all its expressions were stored.</param>
    /// <returns>The problems, if any. A stored expression whose attributes do not fit is named, but does not make the rule invalid.</returns>
    public AlarmRuleValidation Validate(AlarmRule rule, IReadOnlyCollection<DraftEntry>? draft = null, bool isRollback = false)
    {
        ArgumentNullException.ThrowIfNull(rule);
        Func<string, bool>? exists = calendarUsage is null || draft is null ? null : key => calendarUsage.Exists(key, draft);
        var then = draftEvents is null || draft is null ? compiler : compiler.With(kind => draftEvents.Find(kind, draft) is not null);
        var result = then.Compile(rule, OtherKeys(rule), exists, mayGoOn: isRollback ? _ => true : StoredUnchecked(rule.Id));
        return new AlarmRuleValidation(result.Problems.Count == 0, [.. result.Problems.Select(p => new AlarmRuleProblem(p.Code, p.Path, p.Args)), .. Unchecked(result)]);
    }

    private static IEnumerable<AlarmRuleProblem> Unchecked(RuleCompilation result) =>
        result.AttributesUnchecked.Keys.Select(path => new AlarmRuleProblem(AlarmErrors.RuleAttributesUnchecked, path, new Dictionary<string, object?>()));

    /// <summary>
    /// The expressions of the stored rule that go on with their attributes unchecked (EXP §4.5). A changed rule may keep them as they are: a rule can always be switched off or
    /// renamed. One that was right is not among them: a change that makes it wrong is refused.
    /// </summary>
    private Func<string, bool> StoredUnchecked(AlarmRuleId id)
    {
        var before = _all.TryGetValue(id, out var stored) ? compiler.Compile(stored, stored: true).AttributesUnchecked.Values.ToHashSet(StringComparer.Ordinal) : [];
        return before.Contains;
    }

    /// <summary>Creates a rule (a new id and version 1) or replaces one (version + 1).</summary>
    /// <param name="rule">The rule; its id is ignored when <paramref name="create"/>.</param>
    /// <param name="create">Create instead of replace.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The stored rule, or the reason it is refused.</returns>
    public Task<Result<AlarmRule>> SaveAsync(AlarmRule rule, bool create, CancellationToken ct) => SaveAsync(rule, create, null, ct);

    /// <summary>Creates a rule or replaces one, if it still has the version the change was made on.</summary>
    /// <param name="rule">The rule; its id is ignored when <paramref name="create"/>.</param>
    /// <param name="create">Create instead of replace.</param>
    /// <param name="expected">The version it must have (<c>If-Match</c>), or <see langword="null"/>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The stored rule, or the reason it is refused.</returns>
    public Task<Result<AlarmRule>> SaveAsync(AlarmRule rule, bool create, long? expected, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var id = create ? AlarmRuleId.New() : rule.Id;
        return _writes.RunAsync<AlarmRule>(async (commit, token) =>
        {
            using var lease = await LockAsync(token).ConfigureAwait(false);
            var existing = create ? null : _all.GetValueOrDefault(id);
            if (!create && existing is null)
            {
                return Error.NotFound(AlarmErrors.RuleNotFound, ("id", id.ToString()));
            }

            return AlarmWrites.Stale(expected, existing?.Version) is { } stale
                ? stale
                : await StoreAsync(rule with { Id = id, Version = (existing?.Version ?? 0) + 1 }, null, commit, token).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>
    /// Creates the site rule of a template, unless there is one, another rule has its key or a user deleted it (ALM §4.4): asked in the write itself, because
    /// every node installs. A rule from before the states were kept is noted as installed, so that changes of the template are flagged from now on.
    /// </summary>
    /// <param name="template">The template.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether a rule was created, or the reason it is refused.</returns>
    public Task<Result<bool>> InstallAsync(AlarmRule template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        var id = AlarmRuleId.New();
        return _writes.RunAsync<bool>(async (commit, token) =>
        {
            using var lease = await LockAsync(token).ConfigureAwait(false);
            var state = templates is null ? null : (await templates.GetAsync(token).ConfigureAwait(false)).GetValueOrDefault(template.Key);
            var installed = new Dictionary<string, TemplateState> { [template.Key] = new(TemplateStates.Hash(template), false) };
            if (_all.Values.Any(r => r.TemplateKey == template.Key))
            {
                if (templates is not null && state?.Hash is null)
                {
                    await commit(AlarmConfigWrite.Nothing with { Templates = installed }, token).ConfigureAwait(false);
                    await templates.ForgetAsync(CancellationToken.None).ConfigureAwait(false);
                }

                return false;
            }

            if (state is { Dismissed: true } || _all.Values.Any(r => r.Key == template.Key))
            {
                return false;
            }

            var rule = template with { Id = id, Version = 1, TemplateKey = template.Key, Enabled = true };
            var stored = await StoreAsync(rule, installed, commit, token).ConfigureAwait(false);
            return stored.IsSuccess ? true : stored.Error;
        }, ct);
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
        var done = await _writes.RunAsync<AlarmRuleId>(async (commit, token) =>
        {
            using var lease = await LockAsync(token).ConfigureAwait(false);
            if (!_all.TryGetValue(id, out var removed))
            {
                return Error.NotFound(AlarmErrors.RuleNotFound, ("id", id.ToString()));
            }

            var write = AlarmConfigWrite.Nothing with { DeletedRules = [id] };
            if (removed.TemplateKey is { } template)
            {
                write = write with { Templates = new Dictionary<string, TemplateState> { [template] = new(null, Dismissed: true) } };
            }

            await commit(write, token).ConfigureAwait(false);
            ApplyCommitted([], [id], [], []);
            await ForgetTemplatesAsync(write).ConfigureAwait(false);
            return id;
        }, ct).ConfigureAwait(false);
        return done.IsSuccess ? Result.Success() : done.Error;
    }

    /// <summary>Creates (new id) or replaces an override.</summary>
    /// <param name="value">The override.</param>
    /// <param name="create">Create instead of replace.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The stored override, or the reason it is refused.</returns>
    public Task<Result<RuleOverride>> SaveOverrideAsync(RuleOverride value, bool create, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(value);
        var id = create ? Guid.CreateVersion7() : value.Id;
        return _writes.RunAsync<RuleOverride>(async (commit, token) =>
        {
            using var lease = await LockAsync(token).ConfigureAwait(false);
            if (!_all.ContainsKey(value.Rule))
            {
                return Error.NotFound(AlarmErrors.RuleNotFound, ("id", value.Rule.ToString()));
            }

            if (compiler.CheckOverride(value) is { Count: > 0 } problems)
            {
                return Error.Validation(AlarmErrors.OverrideInvalid,
                    [.. problems.Select(p => new FieldError(p.Path, ErrorCode.FromTrusted(p.Code), p.Args))]);
            }

            var existing = _overrides.FirstOrDefault(o => o.Id == id);
            if (!create && existing is null)
            {
                return Error.NotFound(AlarmErrors.OverrideNotFound, ("id", id.ToString()));
            }

            var stored = value with { Id = id, Version = (existing?.Version ?? 0) + 1 };
            await commit(AlarmConfigWrite.Nothing with { Overrides = [stored] }, token).ConfigureAwait(false);
            ApplyCommitted([], [], [stored], []);
            return stored;
        }, ct);
    }

    /// <summary>Deletes an override.</summary>
    /// <param name="id">The override.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    public async Task<Result> DeleteOverrideAsync(Guid id, CancellationToken ct)
    {
        var done = await _writes.RunAsync<Guid>(async (commit, token) =>
        {
            using var lease = await LockAsync(token).ConfigureAwait(false);
            if (!_overrides.Any(o => o.Id == id))
            {
                return Error.NotFound(AlarmErrors.OverrideNotFound, ("id", id.ToString()));
            }

            await commit(AlarmConfigWrite.Nothing with { DeletedOverrides = [id] }, token).ConfigureAwait(false);
            ApplyCommitted([], [], [], [id]);
            return id;
        }, ct).ConfigureAwait(false);
        return done.IsSuccess ? Result.Success() : done.Error;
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

    /// <summary>Compiles a rule, stores it and puts it in force. The caller holds the gate.</summary>
    private async Task<Result<AlarmRule>> StoreAsync(AlarmRule stored, IReadOnlyDictionary<string, TemplateState>? states, CommitAlarms commit, CancellationToken ct)
    {
        var compiled = compiler.Compile(stored, OtherKeys(stored), mayGoOn: StoredUnchecked(stored.Id));
        if (compiled.Problems.Count > 0)
        {
            return Invalid(compiled.Problems);
        }

        // Until the rule is in force, and so found by whoever deletes the calendar.
        if (!Use(compiled.Calendars, []).TryGetValue(out var calendars, out var gone))
        {
            return gone;
        }

        using var use = calendars;
        var write = AlarmConfigWrite.Nothing with { Rules = [stored] };
        write = states is null ? write : write with { Templates = states };
        await commit(write, ct).ConfigureAwait(false);
        ApplyCommitted([stored], [], [], []);
        await ForgetTemplatesAsync(write).ConfigureAwait(false);
        return stored;
    }

    private Task ForgetTemplatesAsync(AlarmConfigWrite written) =>
        templates is null || written.Templates.Count == 0 ? Task.CompletedTask : templates.ForgetAsync(CancellationToken.None);

    private Result<IDisposable> Use(IReadOnlyList<string> calendars, IReadOnlyCollection<DraftEntry> draft)
    {
        if (calendarUsage is null)
        {
            return new NoLease();
        }

        return calendarUsage.Begin(calendars, draft).TryGetValue(out var lease, out var gone)
            ? Result.Success(lease)
            : Error.Conflict(AlarmErrors.RuleCalendarUnknown, ("calendar", gone.Args.GetValueOrDefault("calendar")));
    }

    private static Error Invalid(IReadOnlyList<RuleProblem> problems) =>
        Error.Validation(AlarmErrors.RuleInvalid, [.. problems.Select(p => new FieldError(p.Path, ErrorCode.FromTrusted(p.Code), p.Args))]);

    private HashSet<string> OtherKeys(AlarmRule rule) => [.. _all.Values.Where(r => r.Id != rule.Id).Select(r => r.Key)];

    private List<(AlarmRuleId, IReadOnlyList<AlarmRuleProblem>)> Rebuild()
    {
        var compiled = new List<CompiledRule>();
        var failed = new List<(AlarmRuleId, IReadOnlyList<AlarmRuleProblem>)>();
        var calendars = new List<(AlarmRule, IReadOnlyList<string>)>();
        var withoutCalendar = new HashSet<AlarmRuleId>();
        var placeTypes = new Dictionary<AlarmRuleId, string>();
        var running = rules.Index.Rules.ToDictionary(r => r.Rule.Id);
        var goingOn = new HashSet<AlarmRuleId>();

        // By key: the map has no order, and the order of the rules is the order in which one record raises their alarms.
        foreach (var rule in List())
        {
            var result = compiler.Compile(rule, OtherKeys(rule), stored: true);
            if (result.Calendars.Count > 0)
            {
                calendars.Add((rule, result.Calendars));
            }

            if (result.Problems.Any(p => p.Code == AlarmErrors.RuleCalendarUnknown))
            {
                withoutCalendar.Add(rule.Id);
            }

            if (rule.Scope.NamesPlaces)
            {
                placeTypes[rule.Id] = TypeKey(rule);
            }

            if (result.Compiled is { } c && result.Problems.Count == 0)
            {
                compiled.Add(c);
                List<AlarmRuleProblem> known = [.. Unchecked(result)];
                if (result.LeftOut.Count > 0)
                {
                    var types = string.Join(", ", result.LeftOut.Select(t => t.Value));
                    known.Insert(0, new AlarmRuleProblem(AlarmErrors.RuleTypesLeftOut, "/scope", new Dictionary<string, object?> { ["types"] = types }));
                }

                if (known.Count > 0)
                {
                    failed.Add((rule.Id, known));
                }
            }
            else
            {
                failed.Add((rule.Id, [.. result.Problems.Select(p => new AlarmRuleProblem(p.Code, p.Path, p.Args))]));

                // What it names may come a moment later: a node reads calendars, procedures and rules one after the other (STO §7.4). A rule that
                // left the index meanwhile would miss events and lose its delays, counts and sequences.
                if (rule.Enabled && result.Problems.All(p => p.Code is AlarmErrors.RuleCalendarUnknown or AlarmErrors.RuleProcedureUnknown)
                    && running.TryGetValue(rule.Id, out var before))
                {
                    compiled.Add(before);
                    goingOn.Add(rule.Id);
                }
            }
        }

        _goingOn = goingOn;
        _calendars = calendars;
        _withoutCalendar = withoutCalendar;
        _placeTypes = placeTypes;
        _faults = Faults(failed);
        overrideResolver.SetOverrides(_overrides);
        rules.Replace(RuleIndex.Build(compiled), _all.Keys.ToHashSet());
        return failed;
    }

    private sealed class NoLease : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
