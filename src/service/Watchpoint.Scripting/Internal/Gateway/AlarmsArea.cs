using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>Alarms of scripts (SCR §7 <c>alarms</c>). The rights on an alarm are asked where it is, as for people and automations (ALM §7.3, §7.4).</summary>
internal sealed class AlarmsArea(IAutomationAlarms raising, IAlarmService alarms, IAlarmQuery query, SiteNames names, ITitleTexts titles, TimeProvider time, ILogger<AlarmsArea> logger) : IScriptApiArea
{
    /// <summary>The alarms of one answer.</summary>
    public const int MaxAlarms = 1_000;

    /// <summary>The name of the key of its rule begins with this (ALM §7.4).</summary>
    public const string RulePrefix = "script.";

    private static readonly PermissionCode _view = PermissionCode.FromTrusted(AlarmPermissions.View);
    private static readonly PermissionCode _devices = PermissionCode.FromTrusted("operate.devices.view");

    private readonly AlarmRates _rates = new(query, time, logger);

    public IReadOnlyList<ScriptApiMethod> Methods =>
    [
        new("alarms.raise", RaiseAsync),
        new("alarms.comment", (call, ct) => ChangeAsync(call, (id, actor, c) => alarms.CommentAsync(id, actor, call.Arguments[1].GetString()!, null, c), ct), Cost: 5),
        new("alarms.acknowledge", (call, ct) => ChangeAsync(call, (id, actor, c) => alarms.AcknowledgeAsync(id, actor, c), ct), Cost: 5),
        new("alarms.close", (call, ct) => ChangeAsync(call, (id, actor, c) => alarms.FinishAsync(id, actor, Report(call), c), ct), Cost: 5),
        new("alarms.query", QueryAsync, Cost: 20),
    ];

    private async Task<Result<string>> RaiseAsync(ScriptCall call, CancellationToken ct)
    {
        var asked = call.Arguments[0];
        DeviceId? source = null;
        if (asked.TryGetProperty("source", out var reference))
        {
            var sight = await call.Identity.GetVisibleScopeAsync(_devices, ct).ConfigureAwait(false);
            if (!names.Device(reference, sight).TryGetValue(out var device, out var unknown))
            {
                return unknown;
            }

            source = device.Id;
        }

        var script = call.Call.ScriptId;
        var wanted = new AutomationAlarm(AlarmId.New(), null, null, asked.GetProperty("title").GetString()!, asked.GetProperty("priority").GetInt32(), source, call.Identity.UserId)
        {
            Script = call.Cause,
            ScriptRule = RulePrefix + call.Call.ScriptKey,
        };
        if (!_rates.Begin(script, call.Call.ScriptKey, wanted).TryGetValue(out var alarm, out var error))
        {
            return error;
        }

        var answer = await LogAnswers.AskAsync(c => raising.RaiseAsync(alarm, c), Named, time, ct).ConfigureAwait(false);
        if (answer.TryGetValue(out var id, out error))
        {
            _rates.Ended(script, alarm, id);
            return ScriptJson.Write(new ScriptAlarmRef(id.Value));
        }

        if (error.Code.Value != ScriptErrors.ApiNotConfirmed)
        {
            _rates.Ended(script, alarm, null);
        }

        return error;
    }

    private async Task<Result<string>> ChangeAsync(ScriptCall call, Func<AlarmId, AlarmActor, CancellationToken, Task<Result>> change, CancellationToken ct)
    {
        var reference = call.Arguments[0];
        var text = reference.ValueKind == JsonValueKind.Object ? reference.GetProperty("id").GetString()! : reference.GetString()!;
        if (!AlarmId.TryParse(text, out var id))
        {
            return SiteNames.NotFound(text);
        }

        // Without a session: the rights of the identity decide. One id for the call: asked for again, it is done once.
        var actor = new AlarmActor(call.Identity.UserId, null, ClientKind.Api) { Request = Guid.NewGuid(), Script = call.Cause };
        var answer = await LogAnswers.AskAsync(
            async c => (await change(id, actor, c).ConfigureAwait(false)) is { IsSuccess: false } refused ? refused.Error : Result.Success("null"),
            e => e.Code.Value == AlarmErrors.NotFound ? SiteNames.NotFound(text) : Named(e), time, ct).ConfigureAwait(false);
        return answer;
    }

    private async Task<Result<string>> QueryAsync(ScriptCall call, CancellationToken ct)
    {
        var filter = call.Argument(0);
        var sight = await call.Identity.GetVisibleScopeAsync(_view, ct).ConfigureAwait(false);
        List<LocationId>? places = null;
        if (Member("locations") is { } wanted)
        {
            places = [];
            foreach (var name in wanted.EnumerateArray())
            {
                if (!names.Location(name.GetString()!, sight).TryGetValue(out var place, out var unknown))
                {
                    return unknown;
                }

                places.Add(place);
            }

            if (places.Count == 0)
            {
                return Empty("/0/locations");
            }
        }

        var states = Member("states")?.EnumerateArray().Select(s => Enum.Parse<AlarmState>(s.GetString()!, ignoreCase: true)).ToList();
        if (states is { Count: 0 })
        {
            return Empty("/0/states");
        }

        // ForUser: place, priority and audience are decided as in the list of this user.
        IEnumerable<Alarm> found = query.GetActive(
            new AlarmFilter(Member("minPriority")?.GetInt32(), Member("maxPriority")?.GetInt32(), states, places, ForUser: call.Identity.UserId), sight);
        if (Member("rule")?.GetString() is { } rule)
        {
            found = found.Where(a => a.RuleKey == rule);
        }

        var limit = Member("limit")?.GetInt32();
        var shown = found.Take(limit ?? (MaxAlarms + 1)).ToList();
        if (shown.Count > MaxAlarms)
        {
            return Error.Unprocessable(ScriptErrors.ApiTooManyResults, ("max", MaxAlarms));
        }

        var texts = titles.Render([.. shown.Select(a => a.Title)], call.Identity.Language);
        return ScriptJson.Write(shown.Select((a, i) => new ScriptAlarm(
            a.Id.Value, texts[i], a.RuleKey, a.Priority, a.State, a.Source.Device is { } device ? names.Describe(device) : ScriptEntity.System, a.RaisedAt, a.Count)).ToArray());

        JsonElement? Member(string name) => filter is { ValueKind: JsonValueKind.Object } f && f.TryGetProperty(name, out var value) ? value : null;
    }

    private static string? Report(ScriptCall call) => call.Argument(1) is { } options && options.TryGetProperty("report", out var report) ? report.GetString() : null;

    /// <summary>An empty list is a mistake, never "everything".</summary>
    private static Error Empty(string path) => Error.Validation(ScriptErrors.ApiInvalidArguments, [CommonErrors.RequiredAt(path)]);

    /// <summary>A right that is missing, in the words of scripts.</summary>
    private static Error Named(Error error) =>
        error.Code.Value == AlarmErrors.Forbidden ? Error.Create(error.Kind, ScriptErrors.ApiForbidden, [.. error.Args.Select(a => (a.Key, a.Value))]) : error;
}
