using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Configuration;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>Events of scripts (SCR §7 <c>events</c>): only those the script declares, with what it declares for them.</summary>
internal sealed class EventsArea(IScriptEvents events, TimeProvider time, ILogger<EventsArea> logger) : IScriptApiArea
{
    /// <summary>The events a script may emit in a minute.</summary>
    public const int PerMinute = 60;

    /// <summary>The most bytes of a payload, as JSON.</summary>
    public const int MaxBytes = 16 * 1024;

    private static readonly PermissionCode _emit = PermissionCode.FromTrusted("events.emit.script");

    private readonly CallRates _rates = new(time, PerMinute / 60.0, PerMinute);

    public IReadOnlyList<ScriptApiMethod> Methods => [new("events.emit", EmitAsync, Cost: 5)];

    private async Task<Result<string>> EmitAsync(ScriptCall call, CancellationToken ct)
    {
        if (!await call.Identity.HasPermissionAsync(_emit, ct).ConfigureAwait(false))
        {
            return Error.Forbidden(ScriptErrors.ApiForbidden, ("permission", _emit.Value));
        }

        var kind = ScriptEventTypes.KindOf(call.Call.ScriptKey, call.Arguments[0].GetString()!);
        if (call.Call.EventTypes.FirstOrDefault(t => t.Kind == kind) is not { } type)
        {
            return Error.Validation(ScriptErrors.ApiInvalidArguments,
                [CommonErrors.NotAllowedAt("/0", [.. call.Call.EventTypes.Select(t => t.Kind[(t.Kind.LastIndexOf('.') + 1)..])])]);
        }

        var given = call.Argument(1) ?? JsonSerializer.SerializeToElement(new { });
        if (Encoding.UTF8.GetByteCount(given.GetRawText()) > MaxBytes)
        {
            return Error.Create(ErrorKind.Unprocessable, ScriptErrors.LimitEventSize, ("kilobytes", MaxBytes / 1024));
        }

        List<FieldError> wrong = [.. type.Payload.Validate(given).Select(e => e with { Path = "/1" + e.Path })];
        var payload = new Dictionary<string, WpValue>(StringComparer.Ordinal);
        foreach (var field in wrong.Count > 0 ? [] : given.EnumerateObject().ToList())
        {
            if (Value(field.Value) is { } value)
            {
                payload[field.Name] = value;
            }
            else
            {
                wrong.Add(CommonErrors.InvalidFormatAt("/1/" + field.Name, "number"));
            }
        }

        if (wrong.Count > 0)
        {
            return Error.Validation(ScriptErrors.ApiInvalidArguments, wrong);
        }

        // Only what is emitted counts.
        if (!_rates.Begin(call.Call.ScriptId, 1, int.MaxValue).TryGetValue(out var running, out _))
        {
            if (_rates.Tells(call.Call.ScriptId))
            {
                ScriptingLog.LimitBreached(logger, call.Call.ScriptKey, ScriptErrors.LimitEvents);
            }

            return Error.Create(ErrorKind.TooManyRequests, ScriptErrors.LimitEvents, ("max", PerMinute));
        }

        // One id for the call: asked for again, the event is in the log once.
        var id = Guid.CreateVersion7();
        using (running)
        {
            return await LogAnswers.AskAsync(async c =>
            {
                await events.EmitAsync(id, type, payload, call.Cause, c).ConfigureAwait(false);
                return Result.Success("null");
            }, e => e, time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>A value of a field, which the schema has checked; <see langword="null"/> for a number too large to keep.</summary>
    private static WpValue? Value(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => WpValue.Bool(value.GetBoolean()),
        JsonValueKind.String => WpValue.String(value.GetString()!),
        JsonValueKind.Number when value.TryGetInt64(out var whole) => WpValue.Int(whole),
        JsonValueKind.Number when value.TryGetDecimal(out var number) => WpValue.Decimal(number),
        _ => null,
    };
}
