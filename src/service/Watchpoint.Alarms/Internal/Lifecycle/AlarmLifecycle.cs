using System.Collections.Immutable;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>One transition of an alarm: the record kind (<c>alarm.acknowledged</c>…), the alarm after it, who caused it and what is kept in the timeline.</summary>
/// <param name="Kind">The record kind.</param>
/// <param name="Alarm">The alarm after the transition.</param>
/// <param name="Actor">The actor.</param>
/// <param name="At">When.</param>
/// <param name="Detail">Kind-specific detail for the timeline.</param>
internal sealed record AlarmTransition(string Kind, Alarm Alarm, AlarmActor Actor, DateTimeOffset At, IReadOnlyDictionary<string, object?>? Detail = null)
{
    /// <summary>Gets the script whose doing the system answers with this transition (a rule on its event), when the actor is not that script itself.</summary>
    public ScriptCause? Cause { get; init; }

    /// <summary>Gets the script this comes from, as the actor or as the cause.</summary>
    public ScriptCause? Script => Actor.Script ?? Actor.Cause ?? Cause;
}

/// <summary>What a raise needs to know of its rule (the part of <see cref="AlarmRule"/> that ends up in the alarm).</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Procedure">The procedure in force for the source (override or rule).</param>
/// <param name="ProcedureVersion">Its current version, stored on the alarm.</param>
/// <param name="TitleArgs">The title arguments taken from the triggering event.</param>
internal sealed record RaiseSpec(AlarmRule Rule, ProcedureId? Procedure = null, long? ProcedureVersion = null, IReadOnlyDictionary<string, string>? TitleArgs = null)
{
    /// <summary>The prefix of the title arguments in the detail of <c>alarm.raised</c> (replay rebuilds the title from them).</summary>
    public const string TitleArgPrefix = "titleArg.";

    /// <summary>The title of the alarms: the rule's title key with the rule name and the event arguments, or <c>alarms.title</c> with the rule name.</summary>
    public Message Title
    {
        get
        {
            if (Rule.Display.TitleKey is not { } key)
            {
                return Message.Of("alarms.title", ("name", Name));
            }

            var args = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = Name };
            foreach (var name in Rule.Display.TitleArgs ?? [])
            {
                args[name] = TitleArgs?.GetValueOrDefault(name);
            }

            return new Message(key, args);
        }
    }

    /// <summary>The name of the rule, or what the automation says that raised the alarm.</summary>
    private string Name => TitleArgs?.GetValueOrDefault("name") ?? Rule.Name.Default;
}

/// <summary>
/// The alarms of one partition and their transitions (spec ALM §7.2). One writer: a partition is processed by one worker at a time, and
/// operator actions are posted to it (<c>IPartitionDispatcher</c>). <see cref="All"/> and <see cref="Find"/> may be read from any thread without
/// waiting: every change publishes a new immutable map. Everything else belongs to the worker.
/// </summary>
internal sealed class AlarmLifecycle(int partition, Procedures.IProcedureCatalog? procedures = null)
{
    /// <summary>The longest comment.</summary>
    public const int MaxCommentLength = 2000;

    /// <summary>The longest shelving when the rule has no limit.</summary>
    public static readonly TimeSpan DefaultMaxShelve = TimeSpan.FromHours(24);

    private volatile Version _current = new(ImmutableDictionary<AlarmId, Alarm>.Empty);
    private readonly Dictionary<(AlarmRuleId, AlarmSource), List<AlarmId>> _open = [];
    private readonly HashSet<AlarmId> _changed = [];
    private readonly HashSet<AlarmId> _removed = [];

    // Alarm changed by a transition that is not published yet → the alarm before it.
    private readonly Dictionary<AlarmId, Alarm?> _before = [];

    /// <summary>Gets the partition.</summary>
    public int Partition => partition;

    /// <summary>Gets every alarm, open and closed (closed ones until <see cref="PurgeClosed"/>), as they are at this moment. Any thread.</summary>
    public IReadOnlyList<Alarm> All => _current.List;

    /// <summary>Gets an alarm. Any thread.</summary>
    /// <param name="id">The id.</param>
    /// <returns>The alarm, or <see langword="null"/>.</returns>
    public Alarm? Find(AlarmId id) => _current.Map.GetValueOrDefault(id);

    // The map of the current version; only the worker assigns it.
    private ImmutableDictionary<AlarmId, Alarm> Alarms
    {
        get => _current.Map;
        set => _current = new Version(value);
    }

    /// <summary>Loads an alarm at recovery.</summary>
    /// <param name="alarm">The alarm.</param>
    public void Load(Alarm alarm)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        Alarms = Alarms.SetItem(alarm.Id, alarm);
        if (alarm.IsOpen)
        {
            Index(alarm);
        }
    }

    /// <summary>Returns the alarms changed and the ones removed since the previous call (snapshot contribution).</summary>
    /// <returns>The changes, without what somebody asked for and is not in the log yet: that is told again when it is.</returns>
    public (IReadOnlyList<Alarm> Upserts, IReadOnlyList<AlarmId> Deletes) TakeChanges()
    {
        var waiting = _changed.Union(_removed).Select(id => Unlogged.BeforeAsked(id)).OfType<Alarm>().ToDictionary(a => a.Id);
        var upserts = _changed.Where(id => !waiting.ContainsKey(id) && Alarms.TryGetValue(id, out var a) && a.IsOpen).Select(id => Alarms[id]).ToList();
        var deletes = _removed.Where(id => !waiting.ContainsKey(id)).ToList();
        _changed.IntersectWith(waiting.Keys);
        _removed.IntersectWith(waiting.Keys);
        upserts.AddRange(waiting.Values.Where(a => a.IsOpen));
        return (upserts, deletes);
    }

    /// <summary>Sets an alarm to the state a replayed record says it had (idempotent): used at recovery.</summary>
    /// <param name="body">The record body.</param>
    /// <param name="rule">The rule of the alarm, when it still exists (policy and title of an alarm not in the snapshot).</param>
    /// <param name="kind">The record kind (escalations restore the steps that fired, shelvings their end, procedure answers the answer).</param>
    /// <param name="at">The time of the record.</param>
    public void Replay(History.Contracts.AlarmTransitionBody body, AlarmRule? rule, string? kind = null, DateTimeOffset at = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        var id = AlarmId.From(body.Id);
        var state = AlarmRecordCodec.State(body.EffectiveState);
        var existing = Alarms.GetValueOrDefault(id);
        var alarm = (existing ?? new Alarm
        {
            Id = id,
            RuleId = AlarmRuleId.From(body.RuleId),
            RuleVersion = body.RuleVersion,
            RuleKey = body.RuleKey,
            Source = new AlarmSource(body.SourceId is { } d ? DeviceId.From(d) : null, Guid.TryParse(DetailText(body, "automation"), out var automation) ? AutomationId.From(automation) : null,
                Guid.TryParse(DetailText(body, "script"), out var script) ? ScriptId.From(script) : null),
            Partition = partition,
            State = state,
            Priority = body.Priority,
            InitialPriority = body.InitialPriority,
            Title = rule is null ? Message.Of("alarms.title", ("name", body.RuleKey)) : new RaiseSpec(rule, TitleArgs: ReplayedTitleArgs(body)).Title,
            RaisedAt = body.RaisedAt,
            LastOccurrenceAt = body.LastOccurrenceAt,
            Policy = rule?.Lifecycle ?? new LifecyclePolicy(),
            Audience = rule?.Audience ?? AlarmAudience.Everyone,
        }) with
        {
            State = state,
            Priority = body.Priority,
            Count = body.Count,
            LastOccurrenceAt = body.LastOccurrenceAt,
            AcknowledgedAt = body.AcknowledgedAt,
            AcknowledgedBy = body.AcknowledgedBy is { } by ? UserId.From(by) : null,
            ResolvedAt = body.ResolvedAt,
            ClosedAt = body.ClosedAt,
            ClosedBy = body.ClosedBy is { } cb ? UserId.From(cb) : null,
            Report = body.Report,
            EscalationLevel = body.EscalationLevel,
            Procedure = body.ProcedureId is { } procedure ? ProcedureId.From(procedure) : null,
            ProcedureVersion = body.ProcedureVersion,
            ConditionActive = state is AlarmState.Active or AlarmState.Acknowledged
                || (state == AlarmState.Shelved && (kind == "alarm.occurred" || (existing?.ConditionActive ?? body.ResolvedAt is null))),
        };
        alarm = ReplayShelving(alarm, existing, body, kind, at);
        if (kind == "alarm.procedureAnswered" && DetailText(body, "step") is { } answered && DetailText(body, "answer") is { } answer)
        {
            alarm = alarm with
            {
                ProcedureAnswers = new Dictionary<string, ProcedureAnswer>(alarm.ProcedureAnswers)
                {
                    [answered] = new(answer, body.Detail!.Value.TryGetProperty("falseAlarm", out var falseAlarm) && falseAlarm.ValueKind == System.Text.Json.JsonValueKind.True),
                },
            };
        }

        if (body.Owner is { ValueKind: System.Text.Json.JsonValueKind.Object } owner)
        {
            alarm = alarm with { Owner = System.Text.Json.JsonSerializer.Deserialize(owner, AlarmJson.Info<AlarmOwner>()) };
        }

        if (kind == "alarm.escalated" && body.Detail is { ValueKind: System.Text.Json.JsonValueKind.Object } detail
            && detail.TryGetProperty("step", out var stepElement) && stepElement.TryGetInt32(out var step) && !alarm.EscalatedSteps.Contains(step))
        {
            alarm = alarm with
            {
                EscalatedSteps = [.. alarm.EscalatedSteps, step],
                LouderSound = alarm.LouderSound || (detail.TryGetProperty("louderSound", out var louder) && louder.ValueKind == System.Text.Json.JsonValueKind.True),
            };
        }

        // Changed since the last snapshot, like a transition: the next checkpoint is past this record.
        Store(alarm);
    }

    /// <summary>The shelving after a replayed record: only <c>alarm.shelved</c> says until when, by whom and why; the end is its time plus its duration.</summary>
    private static Alarm ReplayShelving(Alarm alarm, Alarm? existing, History.Contracts.AlarmTransitionBody body, string? kind, DateTimeOffset at)
    {
        if (alarm.State != AlarmState.Shelved)
        {
            return alarm with { ShelvedUntil = null, ShelvedBy = null, ShelveReason = null, StateBeforeShelve = null };
        }

        if (kind != "alarm.shelved")
        {
            return alarm;
        }

        var before = existing is { State: not AlarmState.Shelved } ? existing.State : (body.AcknowledgedAt, body.ResolvedAt) switch
        {
            (null, null) => AlarmState.Active,
            (null, _) => AlarmState.ActiveResolved,
            (_, null) => AlarmState.Acknowledged,
            _ => AlarmState.Resolved,
        };
        return alarm with
        {
            StateBeforeShelve = before,
            ShelvedUntil = TimeSpan.TryParse(DetailText(body, "duration"), System.Globalization.CultureInfo.InvariantCulture, out var duration) ? at + duration : null,
            ShelvedBy = body.Actor?.User is { } user ? UserId.From(user) : null,
            ShelveReason = DetailText(body, "reason"),
        };
    }

    private static string? DetailText(History.Contracts.AlarmTransitionBody body, string name) =>
        body.Detail is { ValueKind: System.Text.Json.JsonValueKind.Object } detail && detail.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Applies a raise request.</summary>
    /// <param name="spec">The rule.</param>
    /// <param name="source">The source.</param>
    /// <param name="priority">The effective priority.</param>
    /// <param name="at">When.</param>
    /// <param name="triggerRecord">The envelope id of the record that caused the raise.</param>
    /// <param name="alarmId">The id of a new alarm; a replay passes the id of the original so it is idempotent.</param>
    /// <returns>The transitions.</returns>
    public IReadOnlyList<AlarmTransition> Raise(RaiseSpec spec, AlarmSource source, int priority, DateTimeOffset at, Guid triggerRecord, AlarmId? alarmId = null)
    {
        var rule = spec.Rule;
        var key = (rule.Id, source);
        if (rule.Lifecycle.Repeat == RepeatBehaviour.Counter && _open.TryGetValue(key, out var ids) && ids.Count > 0)
        {
            var existing = Alarms[ids[^1]];
            var state = existing.State switch
            {
                AlarmState.Resolved => AlarmState.Acknowledged,
                AlarmState.ActiveResolved => AlarmState.Active,
                _ => existing.State,
            };
            var occurred = existing with { State = state, Count = existing.Count + 1, LastOccurrenceAt = at, ConditionActive = true, ResolvedAt = null };
            return [Store(new AlarmTransition("alarm.occurred", occurred, AlarmActor.System, at))];
        }

        var alarm = new Alarm
        {
            Id = alarmId ?? AlarmId.New(),
            RuleId = rule.Id,
            RuleVersion = rule.Version,
            RuleKey = rule.Key,
            Source = source,
            Partition = partition,
            State = AlarmState.Active,
            Priority = priority,
            InitialPriority = priority,
            Title = spec.Title,
            RaisedAt = at,
            LastOccurrenceAt = at,
            Procedure = spec.Procedure ?? rule.Procedure,
            ProcedureVersion = spec.ProcedureVersion,
            TriggerRecordId = triggerRecord,
            Audience = rule.Audience,
            Policy = rule.Lifecycle,
        };
        var detail = spec.TitleArgs is { Count: > 0 } titleArgs
            ? titleArgs.ToDictionary(a => RaiseSpec.TitleArgPrefix + a.Key, a => (object?)a.Value, StringComparer.Ordinal)
            : null;
        return [Store(new AlarmTransition("alarm.raised", alarm, AlarmActor.System, at, detail))];
    }

    /// <summary>Counts one more occurrence of an open alarm.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="at">When.</param>
    /// <returns>The transition, or <see langword="null"/> when the alarm is not open.</returns>
    public AlarmTransition? Occur(AlarmId id, DateTimeOffset at) => Open(id) is not { } alarm ? null
        : Store(new AlarmTransition("alarm.occurred", alarm with { Count = alarm.Count + 1, LastOccurrenceAt = at }, AlarmActor.System, at));

    /// <summary>Applies a resolve request: the condition of the open alarms of (rule, source) ended.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="source">The source.</param>
    /// <param name="at">When.</param>
    /// <returns>The transitions.</returns>
    public IReadOnlyList<AlarmTransition> Resolve(AlarmRuleId rule, AlarmSource source, DateTimeOffset at)
    {
        var result = new List<AlarmTransition>();
        if (!_open.TryGetValue((rule, source), out var ids))
        {
            return result;
        }

        foreach (var id in ids.ToList())
        {
            var alarm = Alarms[id];
            switch (alarm.State)
            {
                case AlarmState.Shelved:
                    Alarms = Alarms.SetItem(id, alarm with { ConditionActive = false });
                    _changed.Add(id);
                    break;
                case AlarmState.Active or AlarmState.Acknowledged:
                    var resolved = alarm with
                    {
                        ConditionActive = false,
                        ResolvedAt = at,
                        State = alarm.State == AlarmState.Active && alarm.Policy.AcknowledgeRequired ? AlarmState.ActiveResolved : AlarmState.Resolved,
                    };
                    result.Add(Store(new AlarmTransition("alarm.resolved", resolved, AlarmActor.System, at)));
                    AutoClose(result, resolved, at);
                    break;
            }
        }

        return result;
    }

    /// <summary>Acknowledges an alarm.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="at">When.</param>
    /// <returns>The transitions, or the reason it is refused.</returns>
    public Result<IReadOnlyList<AlarmTransition>> Acknowledge(AlarmId id, AlarmActor actor, DateTimeOffset at)
    {
        if (Open(id) is not { } alarm)
        {
            return NotFound(id);
        }

        if (alarm.State is AlarmState.Acknowledged or AlarmState.Resolved)
        {
            return Error.Conflict(AlarmErrors.AlreadyAcknowledged, ("by", alarm.AcknowledgedBy?.ToString()), ("at", alarm.AcknowledgedAt));
        }

        if (alarm.State is not (AlarmState.Active or AlarmState.ActiveResolved))
        {
            return Invalid(alarm);
        }

        var next = alarm with
        {
            State = alarm.State == AlarmState.Active ? AlarmState.Acknowledged : AlarmState.Resolved,
            AcknowledgedAt = at,
            AcknowledgedBy = actor.User,
        };
        var result = new List<AlarmTransition> { Store(new AlarmTransition("alarm.acknowledged", next, actor, at)) };
        AutoClose(result, next, at);
        return result;
    }

    /// <summary>Closes an alarm.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="report">The report.</param>
    /// <param name="at">When.</param>
    /// <param name="mayCloseWithoutReport">The actor may close without a report although the rule requires one.</param>
    /// <returns>The transitions, or the reason it is refused.</returns>
    public Result<IReadOnlyList<AlarmTransition>> Close(AlarmId id, AlarmActor actor, string? report, DateTimeOffset at, bool mayCloseWithoutReport = false)
    {
        if (Open(id) is not { } alarm)
        {
            return NotFound(id);
        }

        return RefusalToClose(alarm, report, mayCloseWithoutReport) is { } refusal ? refusal : Single(Close(alarm, actor, report, at));
    }

    /// <summary>Why an alarm cannot be closed as it is.</summary>
    private Error? RefusalToClose(Alarm alarm, string? report, bool mayCloseWithoutReport)
    {
        if (alarm.State == AlarmState.Acknowledged && alarm.ConditionActive)
        {
            if (!alarm.Policy.AllowCloseWhileActive)
            {
                return Error.Conflict(AlarmErrors.CloseWhileActive);
            }
        }
        else if (alarm.State != AlarmState.Resolved)
        {
            return Invalid(alarm);
        }

        if (alarm.Policy.ReportRequired && string.IsNullOrWhiteSpace(report) && !mayCloseWithoutReport)
        {
            return Error.Unprocessable(AlarmErrors.CloseReportRequired);
        }

        if (MissingSteps(alarm) is { Count: > 0 } missing)
        {
            return Error.Unprocessable(AlarmErrors.ProcedureIncomplete, ("steps", string.Join(",", missing)));
        }

        return null;
    }

    /// <summary>Closes an alarm that may still wait for somebody: it is acknowledged first, by the same actor (automations).</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="report">The report.</param>
    /// <param name="at">When.</param>
    /// <param name="mayCloseWithoutReport">Whether the actor may leave out the report.</param>
    /// <returns>The transitions, none for a closed alarm; or the reason it is refused.</returns>
    public Result<IReadOnlyList<AlarmTransition>> Finish(AlarmId id, AlarmActor actor, string? report, DateTimeOffset at, bool mayCloseWithoutReport = false)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (Find(id) is not { } alarm)
        {
            return NotFound(id);
        }

        if (!alarm.IsOpen)
        {
            return Array.Empty<AlarmTransition>();
        }

        if (alarm.State is not (AlarmState.Active or AlarmState.ActiveResolved))
        {
            return Close(id, actor, report, at, mayCloseWithoutReport);
        }

        var next = alarm with
        {
            State = alarm.State == AlarmState.Active ? AlarmState.Acknowledged : AlarmState.Resolved,
            AcknowledgedAt = at,
            AcknowledgedBy = actor.User,
        };
        if (RefusalToClose(next, report, mayCloseWithoutReport) is { } refusal)
        {
            return refusal;
        }

        return new[] { Store(new AlarmTransition("alarm.acknowledged", next, actor, at)), Close(next, actor, report, at) };
    }

    /// <summary>Changes the priority of an alarm.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="priority">The priority.</param>
    /// <param name="at">When.</param>
    /// <returns>The transitions, none when it has the priority; or the reason it is refused.</returns>
    public Result<IReadOnlyList<AlarmTransition>> SetPriority(AlarmId id, AlarmActor actor, int priority, DateTimeOffset at)
    {
        if (Open(id) is not { } alarm)
        {
            return NotFound(id);
        }

        if (priority is < 1 or > 1000)
        {
            return CommonErrors.ValidationFailed([CommonErrors.OutOfRangeAt("/priority", 1, 1000)]);
        }

        return alarm.Priority == priority ? Array.Empty<AlarmTransition>()
            : Single(Store(new AlarmTransition("alarm.priorityChanged", alarm with { Priority = priority }, actor, at,
                new Dictionary<string, object?> { ["from"] = alarm.Priority, ["to"] = priority })));
    }

    /// <summary>Adds a comment.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="text">The text.</param>
    /// <param name="attachments">The attached files.</param>
    /// <param name="at">When.</param>
    /// <returns>The transitions, or the reason it is refused.</returns>
    public Result<IReadOnlyList<AlarmTransition>> Comment(AlarmId id, AlarmActor actor, string text, IReadOnlyList<FileId>? attachments, DateTimeOffset at)
    {
        if (Open(id) is not { } alarm)
        {
            return NotFound(id);
        }

        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxCommentLength)
        {
            return Error.Validation(AlarmErrors.CommentLength, [new FieldError("/text", ErrorCode.FromTrusted(AlarmErrors.CommentLength), new Dictionary<string, object?>())]);
        }

        return Single(new AlarmTransition("alarm.commented", alarm, actor, at,
            new Dictionary<string, object?> { ["text"] = text, ["attachments"] = (attachments ?? []).Select(f => f.Value.ToString()).ToList() }));
    }

    /// <summary>Transfers an alarm to a user or a group.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="to">The new owner.</param>
    /// <param name="message">A message for the new owner.</param>
    /// <param name="at">When.</param>
    /// <returns>The transitions, or the reason it is refused.</returns>
    public Result<IReadOnlyList<AlarmTransition>> Transfer(AlarmId id, AlarmActor actor, AlarmOwner to, string? message, DateTimeOffset at)
    {
        if (Open(id) is not { } alarm)
        {
            return NotFound(id);
        }

        if ((to.User is null) == (to.Group is null))
        {
            return Error.Validation(AlarmErrors.TransferTarget, [new FieldError("/to", ErrorCode.FromTrusted(AlarmErrors.TransferTarget), new Dictionary<string, object?>())]);
        }

        return Single(Store(new AlarmTransition("alarm.transferred", alarm with { Owner = to }, actor, at,
            new Dictionary<string, object?> { ["message"] = message, ["to"] = to.User?.ToString() ?? to.Group?.ToString() })));
    }

    /// <summary>Takes ownership of an alarm.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="at">When.</param>
    /// <returns>The transitions, or the reason it is refused.</returns>
    public Result<IReadOnlyList<AlarmTransition>> TakeOwnership(AlarmId id, AlarmActor actor, DateTimeOffset at) =>
        actor.User is { } user
            ? Transfer(id, actor, new AlarmOwner(user, null), null, at)
            : Error.Validation(AlarmErrors.TransferTarget, [new FieldError("/to", ErrorCode.FromTrusted(AlarmErrors.TransferTarget), new Dictionary<string, object?>())]);

    /// <summary>Shelves an alarm.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="duration">For how long.</param>
    /// <param name="reason">Why.</param>
    /// <param name="at">When.</param>
    /// <param name="actorMax">The longest the actor may shelve (their permission).</param>
    /// <returns>The transitions, or the reason it is refused.</returns>
    public Result<IReadOnlyList<AlarmTransition>> Shelve(AlarmId id, AlarmActor actor, TimeSpan duration, string reason, DateTimeOffset at, TimeSpan? actorMax = null)
    {
        if (Open(id) is not { } alarm)
        {
            return NotFound(id);
        }

        if (alarm.State == AlarmState.Shelved)
        {
            return Invalid(alarm);
        }

        if (duration <= TimeSpan.Zero)
        {
            return Error.Validation(AlarmErrors.ShelveDuration, [new FieldError("/duration", ErrorCode.FromTrusted(AlarmErrors.ShelveDuration), new Dictionary<string, object?>())]);
        }

        var max = alarm.Policy.MaxShelve ?? DefaultMaxShelve;
        if (actorMax is { } limit && limit < max)
        {
            max = limit;
        }

        if (duration > max)
        {
            return Error.Unprocessable(AlarmErrors.ShelveTooLong, ("max", max.ToString("c")));
        }

        var shelved = alarm with
        {
            State = AlarmState.Shelved,
            StateBeforeShelve = alarm.State,
            ShelvedUntil = at + duration,
            ShelvedBy = actor.User,
            ShelveReason = reason,
        };
        return Single(Store(new AlarmTransition("alarm.shelved", shelved, actor, at,
            new Dictionary<string, object?> { ["duration"] = duration.ToString("c"), ["reason"] = reason })));
    }

    /// <summary>Ends the shelving of an alarm (by an operator, or the system at expiry).</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="at">When.</param>
    /// <returns>The transitions, or the reason it is refused.</returns>
    public Result<IReadOnlyList<AlarmTransition>> Unshelve(AlarmId id, AlarmActor actor, DateTimeOffset at)
    {
        if (Open(id) is not { State: AlarmState.Shelved } alarm)
        {
            return Alarms.TryGetValue(id, out var a) && a.IsOpen ? Invalid(a) : NotFound(id);
        }

        var before = alarm.StateBeforeShelve ?? AlarmState.Active;
        var restored = alarm with { ShelvedUntil = null, ShelvedBy = null, ShelveReason = null, StateBeforeShelve = null };
        var result = new List<AlarmTransition>();
        if (alarm.ConditionActive)
        {
            restored = restored with { State = before is AlarmState.Active or AlarmState.ActiveResolved ? AlarmState.Active : AlarmState.Acknowledged };
            result.Add(Store(new AlarmTransition("alarm.unshelved", restored, actor, at)));
        }
        else if (!alarm.Policy.AcknowledgeRequired)
        {
            restored = restored with { State = AlarmState.Resolved, ResolvedAt = at };
            result.Add(Store(new AlarmTransition("alarm.unshelved", restored, actor, at)));
            if (MissingSteps(restored).Count == 0)
            {
                result.Add(Close(restored, AlarmActor.System, null, at));
            }
        }
        else
        {
            restored = restored with { State = AlarmState.Resolved, ResolvedAt = at };
            result.Add(Store(new AlarmTransition("alarm.unshelved", restored, actor, at)));
        }

        return result;
    }

    /// <summary>
    /// Fires the due escalation steps of the open alarms (spec ALM §11): a step is due <c>After</c> its alarm was raised and fires once,
    /// when its <c>When</c> holds (a step whose condition does not hold yet stays pending, e.g. <c>RepeatedCount</c>). Firing raises the
    /// priority (<c>alarm.priorityChanged</c>) when asked, records <c>alarm.escalated</c> with the new level, and sets the louder-sound flag.
    /// Shelved alarms do not escalate; closing an alarm cancels its remaining steps. The steps come from the current version of the rule.
    /// </summary>
    /// <param name="now">The time.</param>
    /// <param name="rules">The current rules.</param>
    /// <returns>The transitions.</returns>
    public IReadOnlyList<AlarmTransition> Escalate(DateTimeOffset now, Func<AlarmRuleId, AlarmRule?> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var result = new List<AlarmTransition>();
        foreach (var alarm in All.Where(a => a.IsOpen && a.State != AlarmState.Shelved).OrderBy(a => a.RaisedAt).ThenBy(a => a.Id.Value).ToList())
        {
            if (rules(alarm.RuleId) is not { Escalation.Count: > 0 } rule)
            {
                continue;
            }

            var current = alarm;
            for (var i = 0; i < rule.Escalation.Count; i++)
            {
                var step = rule.Escalation[i];
                if (current.EscalatedSteps.Contains(i) || current.RaisedAt + step.After > now || !Applies(step, current))
                {
                    continue;
                }

                if (step.RaisePriorityTo is { } to && to < current.Priority)
                {
                    var from = current.Priority;
                    current = current with { Priority = to };
                    result.Add(new AlarmTransition("alarm.priorityChanged", current, AlarmActor.System, now,
                        new Dictionary<string, object?> { ["from"] = from, ["to"] = to, ["step"] = i }));
                }

                current = current with
                {
                    EscalationLevel = current.EscalationLevel + 1,
                    EscalatedSteps = [.. current.EscalatedSteps, i],
                    LouderSound = current.LouderSound || step.LouderSound,
                };
                result.Add(new AlarmTransition("alarm.escalated", current, AlarmActor.System, now, new Dictionary<string, object?>
                {
                    ["level"] = current.EscalationLevel,
                    ["step"] = i,
                    ["groups"] = step.NotifyGroups.Select(g => g.Value.ToString()).ToList(),
                    ["louderSound"] = step.LouderSound,
                }));
            }

            if (!ReferenceEquals(current, alarm))
            {
                // Stored once: a reader sees the new priority and the new level together, never half an escalation.
                Store(current);
            }
        }

        return result;
    }

    private static bool Applies(EscalationStep step, Alarm alarm) => step.When switch
    {
        EscalationWhen.NotAcknowledged => alarm.State is AlarmState.Active or AlarmState.ActiveResolved,
        EscalationWhen.NotResolved => alarm.ConditionActive,
        EscalationWhen.NotClosed => alarm.IsOpen,
        EscalationWhen.RepeatedCount => step.RepeatCountThreshold is { } threshold && alarm.Count >= threshold,
        _ => false,
    };

    /// <summary>Forgets closed alarms older than the cache time.</summary>
    /// <param name="olderThan">Closed before this time.</param>
    public void PurgeClosed(DateTimeOffset olderThan)
    {
        var old = All.Where(a => a is { State: AlarmState.Closed, ClosedAt: { } closed } && closed < olderThan).Select(a => a.Id).ToList();
        if (old.Count > 0)
        {
            Alarms = Alarms.RemoveRange(old);
        }
    }

    /// <summary>
    /// The tick of a partition that another node runs: forgets what is too old to show. That node writes the snapshots; what changed here is
    /// remembered as long as the closed alarms, for the case that this node gains the partition and keeps what it holds (spec STA §8.3).
    /// </summary>
    /// <param name="olderThan">Closed before this time.</param>
    public void Forget(DateTimeOffset olderThan)
    {
        PurgeClosed(olderThan);
        _changed.RemoveWhere(id => !Alarms.ContainsKey(id));
        _removed.RemoveWhere(id => !Alarms.ContainsKey(id));
    }

    /// <summary>Ends the shelving of the alarms whose time is up. A shelving without an end is over: an alarm must not stay hidden for ever.</summary>
    /// <param name="now">The time.</param>
    /// <returns>The transitions.</returns>
    public IReadOnlyList<AlarmTransition> ExpireShelving(DateTimeOffset now)
    {
        var due = All.Where(a => a.State == AlarmState.Shelved && (a.ShelvedUntil is not { } until || until <= now)).Select(a => a.Id).ToList();
        return [.. due.SelectMany(id => Unshelve(id, AlarmActor.System, now).TryGetValue(out var t, out _) ? t : [])];
    }

    /// <summary>Records a procedure answer.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="stepId">The step.</param>
    /// <param name="answer">The answer.</param>
    /// <param name="at">When.</param>
    /// <returns>The transitions, or the reason it is refused.</returns>
    public Result<IReadOnlyList<AlarmTransition>> AnswerProcedureStep(AlarmId id, AlarmActor actor, string stepId, ProcedureAnswer answer, DateTimeOffset at)
    {
        if (Open(id) is not { } alarm)
        {
            return NotFound(id);
        }

        ArgumentNullException.ThrowIfNull(answer);
        var step = ProcedureOf(alarm)?.Steps.FirstOrDefault(s => s.Id == stepId);
        if (step is null)
        {
            return Error.NotFound(AlarmErrors.ProcedureStepUnknown, ("step", stepId));
        }

        if (Procedures.ProcedureRules.AnswerProblem(step, answer.Value) is { } expected)
        {
            return Error.Validation(AlarmErrors.ProcedureAnswerInvalid,
                [new FieldError("/value", ErrorCode.FromTrusted(AlarmErrors.ProcedureAnswerInvalid), new Dictionary<string, object?> { ["expected"] = expected })]);
        }

        var answers = new Dictionary<string, ProcedureAnswer>(alarm.ProcedureAnswers) { [stepId] = answer };
        var detail = new Dictionary<string, object?> { ["step"] = stepId, ["answer"] = answer.Value, ["falseAlarm"] = answer.FalseAlarm };
        if (Procedures.ProcedureRules.PhotoOf(step, answer.Value) is { } photo)
        {
            // Named as a comment names its files (ALM §7.5).
            detail["attachments"] = new List<string> { photo.Value.ToString() };
        }

        return Single(Store(new AlarmTransition("alarm.procedureAnswered", alarm with { ProcedureAnswers = answers }, actor, at, detail)));
    }

    private static Result<IReadOnlyList<AlarmTransition>> Single(AlarmTransition t) => new[] { t };

    /// <summary>The procedure version the alarm was raised with (the current one when the version is unknown).</summary>
    /// <param name="alarm">The alarm.</param>
    /// <returns>The procedure, or <see langword="null"/>.</returns>
    public Procedure? ProcedureOf(Alarm alarm)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        if (procedures is null || alarm.Procedure is not { } id)
        {
            return null;
        }

        return (alarm.ProcedureVersion is { } version ? procedures.Version(id, version) : null) ?? procedures.Current(id);
    }

    private IReadOnlyList<string> MissingSteps(Alarm alarm) =>
        ProcedureOf(alarm) is { } procedure ? Procedures.ProcedureRules.Missing(procedure, alarm.ProcedureAnswers) : [];

    private static Error NotFound(AlarmId id) => Error.NotFound(AlarmErrors.NotFound, ("id", id.ToString()));

    private static Error Invalid(Alarm alarm) => Error.Conflict(AlarmErrors.InvalidState, ("state", alarm.State.ToString()));

    private Alarm? Open(AlarmId id) => Alarms.TryGetValue(id, out var a) && a.IsOpen ? a : null;

    private void AutoClose(List<AlarmTransition> result, Alarm alarm, DateTimeOffset at)
    {
        if (alarm.State != AlarmState.Resolved)
        {
            return;
        }

        // A procedure with mandatory steps still to answer keeps the alarm open for the operator (ALM §12).
        if ((!alarm.Policy.AcknowledgeRequired || (alarm.Policy.AutoCloseWhenResolvedAndAcknowledged && !alarm.Policy.ReportRequired)) && MissingSteps(alarm).Count == 0)
        {
            result.Add(Close(alarm, AlarmActor.System, null, at));
        }
    }

    /// <summary>
    /// Ends the open alarms whose rule or device is gone (spec ALM §10, ALM-U-100…103): a deleted rule or device closes its alarms by the
    /// system with a reason (resolving them first when their condition is still active); a disabled state or health rule resolves its alarms.
    /// </summary>
    /// <param name="now">The time.</param>
    /// <param name="rules">The rules in force.</param>
    /// <param name="ruleDeleted">Whether a rule was deleted.</param>
    /// <param name="deviceDeleted">Whether a device was deleted.</param>
    /// <returns>The transitions.</returns>
    public IReadOnlyList<AlarmTransition> Reconcile(DateTimeOffset now, Func<AlarmRuleId, AlarmRule?> rules, Func<AlarmRuleId, bool> ruleDeleted,
        Func<DeviceId, bool> deviceDeleted)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(ruleDeleted);
        ArgumentNullException.ThrowIfNull(deviceDeleted);
        var result = new List<AlarmTransition>();
        foreach (var alarm in All.Where(a => a.IsOpen).OrderBy(a => a.RaisedAt).ThenBy(a => a.Id.Value).ToList())
        {
            if (ruleDeleted(alarm.RuleId))
            {
                EndBySystem(result, alarm, "ruleDeleted", now);
            }
            else if (alarm.Source.Device is { } device && deviceDeleted(device))
            {
                EndBySystem(result, alarm, "deviceDeleted", now);
            }
            else if (alarm.ConditionActive && rules(alarm.RuleId) is { Enabled: false, Trigger: RuleTrigger.OnState or RuleTrigger.OnHealth } rule)
            {
                result.AddRange(Resolve(rule.Id, alarm.Source, now));
            }
        }

        return result;
    }

    private static Dictionary<string, string>? ReplayedTitleArgs(History.Contracts.AlarmTransitionBody body)
    {
        if (body.Detail is not { ValueKind: System.Text.Json.JsonValueKind.Object } detail)
        {
            return null;
        }

        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in detail.EnumerateObject())
        {
            if (property.Name.StartsWith(RaiseSpec.TitleArgPrefix, StringComparison.Ordinal) && property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                args[property.Name[RaiseSpec.TitleArgPrefix.Length..]] = property.Value.GetString()!;
            }
        }

        return args.Count == 0 ? null : args;
    }

    private void EndBySystem(List<AlarmTransition> result, Alarm alarm, string reason, DateTimeOffset at)
    {
        var detail = new Dictionary<string, object?> { ["reason"] = reason };
        if (alarm.ConditionActive && alarm.State is AlarmState.Active or AlarmState.Acknowledged)
        {
            alarm = alarm with { ConditionActive = false, ResolvedAt = at, State = AlarmState.Resolved };
            result.Add(Store(new AlarmTransition("alarm.resolved", alarm, AlarmActor.System, at, detail)));
        }

        var closed = alarm with { State = AlarmState.Closed, ConditionActive = false, ClosedAt = at, ClosedBy = null, ShelvedUntil = null };
        result.Add(Store(new AlarmTransition("alarm.closed", closed, AlarmActor.System, at, detail)));
    }

    private AlarmTransition Close(Alarm alarm, AlarmActor actor, string? report, DateTimeOffset at)
    {
        var closed = alarm with { State = AlarmState.Closed, ClosedAt = at, ClosedBy = actor.User, Report = report };
        return Store(new AlarmTransition("alarm.closed", closed, actor, at));
    }

    /// <summary>Gets the transitions whose records are not in the log yet.</summary>
    public UnloggedTransitions Unlogged { get; } = new();

    /// <summary>The alarm of a transition as it was before the transitions made since the last call.</summary>
    /// <param name="t">The transition.</param>
    /// <returns>The alarm; <see langword="null"/> when they raised it.</returns>
    public Alarm? TakeBefore(AlarmTransition t) => _before.Remove(t.Alarm.Id, out var before) ? before : t.Alarm;

    /// <summary>Sets an alarm back to what the log says of it, without a transition.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="logged">The alarm; <see langword="null"/>: the log does not have it.</param>
    public void Reset(AlarmId id, Alarm? logged)
    {
        if (logged is null && Alarms.TryGetValue(id, out var unknown))
        {
            // Out of the open alarms, then out of the list.
            Store(unknown with { State = AlarmState.Closed });
            Alarms = Alarms.Remove(id);
            _changed.Remove(id);
        }
        else if (logged is not null)
        {
            Store(logged);
        }
    }

    private AlarmTransition Store(AlarmTransition t)
    {
        _before.TryAdd(t.Alarm.Id, Alarms.GetValueOrDefault(t.Alarm.Id));
        Store(t.Alarm);
        return t;
    }

    private void Store(Alarm alarm)
    {
        Alarms = Alarms.SetItem(alarm.Id, alarm);
        _changed.Add(alarm.Id);
        if (alarm.IsOpen)
        {
            Index(alarm);
        }
        else
        {
            var key = (alarm.RuleId, alarm.Source);
            if (_open.TryGetValue(key, out var ids) && ids.Remove(alarm.Id) && ids.Count == 0)
            {
                _open.Remove(key);
            }

            _removed.Add(alarm.Id);
        }
    }

    private void Index(Alarm alarm)
    {
        var key = (alarm.RuleId, alarm.Source);
        if (!_open.TryGetValue(key, out var ids))
        {
            _open[key] = ids = [];
        }

        if (!ids.Contains(alarm.Id))
        {
            ids.Add(alarm.Id);
        }
    }

    /// <summary>The alarms after one change. The list is built by the first reader that goes over them all (two may build it at once: same content).</summary>
    private sealed class Version(ImmutableDictionary<AlarmId, Alarm> map)
    {
        private Alarm[]? _list;

        public ImmutableDictionary<AlarmId, Alarm> Map => map;

        public Alarm[] List => _list ??= [.. map.Values];
    }
}
