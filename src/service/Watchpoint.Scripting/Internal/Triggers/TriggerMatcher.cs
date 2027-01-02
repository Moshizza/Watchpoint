using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Internal.Gateway;

namespace Watchpoint.Scripting.Internal.Triggers;

/// <summary>
/// Which handlers a record starts, and what they are told (SCR §8). The rights of the identity are asked for each record: what it may not see starts nothing.
/// The values are those of the record, never those this node knows meanwhile.
/// </summary>
internal sealed class TriggerMatcher(
    TriggerTable table, TriggerCalls calls, ILogRecordTypeRegistry records, IRegistryReader registry, SiteNames names, Selectors selectors, PersonalData personal,
    IUserDirectory users, IPermissionEvaluator evaluator, IAlarmQuery alarms, ICommandService commands, ITitleTexts titles, ScriptErrorTexts texts, TimeProvider time,
    ILogger<TriggerMatcher> logger)
{
    /// <summary>How long it waits for this node to know an alarm or a command that is in the log already.</summary>
    public static readonly TimeSpan KnownWithin = TimeSpan.FromSeconds(2);

    /// <summary>The records that end a command, and how scripts call that.</summary>
    public static readonly FrozenDictionary<string, string> Outcomes = new Dictionary<string, string>
    {
        [CommandRecordKinds.Rejected] = "rejected",
        [CommandRecordKinds.ApprovalRejected] = "rejected",
        [CommandRecordKinds.Succeeded] = "succeeded",
        [CommandRecordKinds.Failed] = "failed",
        [CommandRecordKinds.TimedOut] = "timedOut",
        [CommandRecordKinds.Expired] = "expired",
        [CommandRecordKinds.Cancelled] = "cancelled",
        [CommandRecordKinds.Unverified] = "unverified",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly TimeSpan _look = TimeSpan.FromMilliseconds(50);
    private static readonly PermissionCode _devices = PermissionCode.FromTrusted("operate.devices.view");
    private static readonly PermissionCode _events = PermissionCode.FromTrusted(EventPermissions.View);
    private static readonly PermissionCode _system = PermissionCode.FromTrusted(EventPermissions.SystemEventsView);
    private static readonly PermissionCode _alarms = PermissionCode.FromTrusted(AlarmPermissions.View);
    private static readonly PermissionCode _personal = PermissionCode.FromTrusted(PersonalData.Permission);

    private long _gaveUp;

    /// <summary>Starts what a record starts.</summary>
    /// <param name="record">The record.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task that ends when every handler is on its way.</returns>
    public Task OnRecordAsync(LogRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        var e = record.Envelope;
        return e.Kind switch
        {
            RecordKinds.Property => OnPropertyAsync(record, ct),
            RecordKinds.Event => record.BodyAs<EventRecordBody>(records) is { Replayed: false } body
                ? OnEventAsync(e, body.Path, body.Payload, body.Severity, null, ct) : Task.CompletedTask,
            HistoryRecordKinds.SysEvent => record.BodyAs<SysEventBody>(records) is var body
                ? OnEventAsync(e, body.Kind, body.Payload, body.Severity ?? Severity.Normal, body.PersonalFields ?? [], ct) : Task.CompletedTask,
            _ when Outcomes.TryGetValue(e.Kind, out var outcome) => OnCommandAsync(e, outcome, ct),
            _ when e.Kind.StartsWith("alarm.", StringComparison.Ordinal) => OnAlarmAsync(record, e.Kind["alarm.".Length..], ct),
            _ => Task.CompletedTask,
        };
    }

    private async Task OnPropertyAsync(LogRecord record, CancellationToken ct)
    {
        var e = record.Envelope;
        var body = record.BodyAs<PropertyRecordBody>(records);
        if (Others("property", body.Path, e) is not { Count: > 0 } listeners
            || body.Prev is not { } before || before == body.Value // the first value known, or another quality only; that there was none is a value, too
            || e.Dev is not { } id || !registry.GetDevice(id).TryGetValue(out var device, out _) || !PropertyPath.Parse(body.Path).TryGetValue(out var path, out _))
        {
            return;
        }

        foreach (var (listener, identity) in listeners)
        {
            if (!Covers(listener, id, await identity.GetVisibleScopeAsync(_devices, ct).ConfigureAwait(false)))
            {
                continue;
            }

            var (now, then) = (body.Value, before);
            if (personal.In(device.Type, path) && !SiteNames.Sees(await identity.GetVisibleScopeAsync(_personal, ct).ConfigureAwait(false), id))
            {
                (now, then) = (personal.Remove(device.Type, path, now), personal.Remove(device.Type, path, then));
                if (now == then)
                {
                    continue; // All that changed is what it may not see.
                }
            }

            Start(listener, e, new ScriptPropertyChange(
                TimeOf(e), names.Describe(id), body.Path, body.Quality is Quality.Good or Quality.Uncertain ? ScriptJson.Plain(now) : null, ScriptJson.Plain(then), body.Quality));
        }
    }

    /// <summary>An event of a device, of a server or of the system.</summary>
    private async Task OnEventAsync(LogEnvelope e, string path, IReadOnlyDictionary<string, WpValue> payload, Severity severity, IReadOnlyCollection<string>? declared, CancellationToken ct)
    {
        foreach (var (listener, identity) in Others("event", path, e))
        {
            var sight = await identity.GetVisibleScopeAsync(_events, ct).ConfigureAwait(false);
            var seen = e.Dev is { } device ? Covers(listener, device, sight)
                : !listener.NamesDevices && (e.Srv is null ? await identity.HasPermissionAsync(_system, ct).ConfigureAwait(false) : sight.IsEverything);
            if (!seen)
            {
                continue;
            }

            var people = await identity.GetVisibleScopeAsync(_personal, ct).ConfigureAwait(false);
            var hidden = (e.Dev is { } of ? SiteNames.Sees(people, of) : people.IsEverything) ? []
                : declared ?? personal.OfEvent(e.Dev is { } from && registry.GetDevice(from).TryGetValue(out var known, out _) ? known.Type : null, path, payload.Keys);
            var shown = payload.Where(f => !hidden.Contains(f.Key)).ToDictionary(f => f.Key, f => ScriptJson.Plain(f.Value), StringComparer.Ordinal);
            if (listener.Member("payload") is { } wanted && !wanted.EnumerateObject().All(w => shown.TryGetValue(w.Name, out var value) && Is(value, w.Value)))
            {
                continue;
            }

            Start(listener, e, new ScriptEventRecord(e.Id, TimeOf(e), path, severity, SourceOf(e), shown));
        }
    }

    private async Task OnAlarmAsync(LogRecord record, string transition, CancellationToken ct)
    {
        var e = record.Envelope;
        if (Others("alarm", transition, e) is not { Count: > 0 } listeners)
        {
            return;
        }

        var body = record.BodyAs<AlarmTransitionBody>(records);
        var id = AlarmId.From(body.Id);
        Alarm? alarm = null;
        foreach (var (listener, identity) in listeners)
        {
            if ((listener.Member("rule")?.GetString() is { } rule && rule != body.RuleKey)
                || listener.Member("minPriority")?.GetInt32() > body.Priority || listener.Member("maxPriority")?.GetInt32() < body.Priority)
            {
                continue;
            }

            alarm ??= await KnownAsync(() => alarms.Get(id).TryGetValue(out var known, out _) ? known : null, e, ct).ConfigureAwait(false);
            if (alarm is null)
            {
                return; // Nobody can say who may see it.
            }

            var sight = await identity.GetVisibleScopeAsync(_alarms, ct).ConfigureAwait(false);
            if (!alarms.Sees(alarm, identity.UserId, sight) || (listener.NamesDevices && !(alarm.Source.Device is { } source && Covers(listener, source, sight))))
            {
                continue;
            }

            Start(listener, e, new ScriptAlarmChange(TimeOf(e), transition, new ScriptAlarm(
                body.Id, titles.Render([alarm.Title], identity.Language)[0], body.RuleKey, body.Priority, Enum.Parse<AlarmState>(body.EffectiveState.ToString()),
                alarm.Source.Device is { } device ? names.Describe(device) : ScriptEntity.System, body.RaisedAt, body.Count)));
        }
    }

    private async Task OnCommandAsync(LogEnvelope e, string outcome, CancellationToken ct)
    {
        if (e.Corr.Command is not { } id || e.Dev is not { } device || Others("commandResult", outcome, e) is not { Count: > 0 } listeners)
        {
            return;
        }

        // Why it failed is known once this node has read the end of it too.
        var command = await KnownAsync(() => commands.Get(id).TryGetValue(out var known, out _) && known.CompletedAt is not null ? known : null, e, ct).ConfigureAwait(false);
        foreach (var (listener, identity) in command is null ? [] : listeners)
        {
            if ((listener.Member("command")?.GetString() is { } path && path != command!.Path.Value)
                || !Covers(listener, device, await identity.GetVisibleScopeAsync(_devices, ct).ConfigureAwait(false)))
            {
                continue;
            }

            Start(listener, e, new ScriptCommandResult(id.Value, names.Describe(device), command!.Path.Value, outcome == "succeeded", Enum.Parse<CommandState>(outcome, ignoreCase: true), false,
                outcome == "succeeded" ? null : ScriptCommandError.Of(command.Failure, null, texts, identity.Language)));
        }
    }

    /// <summary>Who listens, without the script that caused the record itself, each with its identity as it is now.</summary>
    private List<(Listener Listener, ScriptIdentity Identity)> Others(string kind, string of, LogEnvelope e) =>
        [.. table.Current.Of(kind, of).Where(l => l.Script.ScriptId != e.Corr.Script?.Id.Value).Select(l => (l, new ScriptIdentity(l.Script.Identity, users, evaluator, time)))];

    private bool Covers(Listener listener, DeviceId device, IVisibleScope sight)
    {
        var covers = listener.Covers(device, sight, registry, names, selectors, out var problem);
        if (problem is not null)
        {
            ScriptingLog.TriggerNamesNothing(logger, listener.Script.Key, listener.Script.Version, listener.Kind, texts.Of(problem, "en"));
        }

        return covers;
    }

    private void Start<T>(Listener listener, LogEnvelope e, T argument) => calls.Start(listener, ScriptJson.Write(argument), e.Ts, (e.Corr.Script?.Depth ?? 0) + 1);

    /// <summary>
    /// What this node knows of an alarm or a command: it reads the log on a way of its own, and can be a moment behind. When that moment was too long once, the
    /// others do not wait for a minute.
    /// </summary>
    private async Task<T?> KnownAsync<T>(Func<T?> look, LogEnvelope e, CancellationToken ct)
        where T : class
    {
        var begun = time.GetTimestamp();
        while (true)
        {
            if (look() is { } known)
            {
                return known;
            }

            if (Volatile.Read(ref _gaveUp) is var last && last != 0 && time.GetElapsedTime(last) < TimeSpan.FromMinutes(1))
            {
                return null;
            }

            if (time.GetElapsedTime(begun) >= KnownWithin)
            {
                Volatile.Write(ref _gaveUp, time.GetTimestamp());
                ScriptingLog.RecordUnknown(logger, e.Id, e.Kind);
                return null;
            }

            await Task.Delay(_look, time, ct).ConfigureAwait(false);
        }
    }

    private ScriptEntity SourceOf(LogEnvelope e) =>
        e.Dev is { } device ? names.Describe(device)
        : e.Srv is { } id && registry.GetServer(id).TryGetValue(out var server, out _)
            ? new ScriptEntity("server", id.Value.ToString("D"), server.DisplayName?.Default ?? server.VendorName, server.Type.Id.Value, server.LocationId.Value)
            : ScriptEntity.System;

    /// <summary>When it happened, as the system says it came from; else when it arrived.</summary>
    private static DateTimeOffset TimeOf(LogEnvelope e) => e.Src ?? e.Ts;

    private static bool Is(JsonNode? value, JsonElement wanted) => value is JsonValue v && wanted.ValueKind switch
    {
        JsonValueKind.String => v.TryGetValue<string>(out var text) ? text == wanted.GetString() : v.GetValueKind() == JsonValueKind.String && v.ToString() == wanted.GetString(),
        JsonValueKind.Number => v.GetValueKind() == JsonValueKind.Number && wanted.TryGetDecimal(out var number) && decimal.TryParse(
            v.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var own) && own == number,
        _ => v.GetValueKind() == wanted.ValueKind,
    };
}
