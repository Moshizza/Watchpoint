using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>
/// The devices of scripts (SCR §7 <c>virtual</c>, §8 <i>Virtual devices</i>). A script reaches only its own ones, and needs the right for the place of each at every call.
/// </summary>
internal sealed class VirtualArea(
    IRegistryReader registry, IRegistryWriter writer, IObservationIngest ingest, IStateReader states, ITypeCatalog types, IRightsEvaluator rights, SiteNames names, TimeProvider time,
    ILogger<VirtualArea> logger, ILicenceProjection? licence = null, IAuditSink? audit = null) : IScriptApiArea, IAsyncDisposable
{
    /// <summary>The devices a script may have.</summary>
    public const int MaxDevices = 200;

    /// <summary>The devices it may define, change and remove in a minute.</summary>
    public const int ChangesPerMinute = 60;

    /// <summary>The values and states it may set in a minute.</summary>
    public const int ValuesPerMinute = 600;

    /// <summary>How often a device is read again when somebody else wrote it at the same moment.</summary>
    private const int Attempts = 3;

    private static readonly PermissionCode _virtual = PermissionCode.FromTrusted("devices.virtual.script");
    private static readonly PermissionCode _view = PermissionCode.FromTrusted("operate.devices.view");

    private readonly ScriptDevices _devices = new(registry);
    private readonly CallRates _changes = new(time, ChangesPerMinute / 60.0, ChangesPerMinute);
    private readonly CallRates _values = new(time, ValuesPerMinute / 60.0, ValuesPerMinute);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _turns = new();
    private readonly AuditOutbox _audit = new(audit, time, ex => ScriptingLog.AuditFailed(logger, ex), (action, lost) => ScriptingLog.AuditLost(logger, action, lost));

    public IReadOnlyList<ScriptApiMethod> Methods =>
    [
        new("virtual.define", (call, ct) => InTurnAsync(call, DefineAsync, ct), Cost: 5),
        new("virtual.set", SetAsync),
        new("virtual.health", HealthAsync),
        new("virtual.remove", (call, ct) => InTurnAsync(call, RemoveAsync, ct), Cost: 5),
    ];

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _audit.DisposeAsync();

    /// <summary>One change of the devices of a script after the other: the limit is counted on what is there.</summary>
    private async Task<Result<string>> InTurnAsync(ScriptCall call, Func<ScriptCall, CancellationToken, Task<Result<string>>> change, CancellationToken ct)
    {
        var turn = _turns.GetOrAdd(call.Call.ScriptId, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var answer = await change(call, ct).ConfigureAwait(false);
                if (attempt == Attempts || answer.IsSuccess || answer.Error.Code.Value != CommonErrorCodes.VersionConflict.Value)
                {
                    return answer;
                }
            }
        }
        finally
        {
            turn.Release();
        }
    }

    private async Task<Result<string>> DefineAsync(ScriptCall call, CancellationToken ct)
    {
        var asked = call.Arguments[0];
        var (script, id, name) = (call.Call.ScriptId, asked.GetProperty("id").GetString()!, asked.GetProperty("name").GetString()!);
        if (!(await PlaceAsync(call, asked.GetProperty("location").GetString()!, ct).ConfigureAwait(false)).TryGetValue(out var place, out var refused)
            || !Type(asked.GetProperty("type").GetString()!).TryGetValue(out var type, out refused))
        {
            return refused;
        }

        var before = _devices.Find(script, id);
        if (before is not null)
        {
            if (before.Type.Id != type.Id)
            {
                return Error.Conflict(ScriptErrors.VirtualOtherType, ("id", id), ("type", before.Type.Id.Value));
            }

            if (Refusal(call, before.LocationId) is { } notThere)
            {
                return notThere;
            }
        }

        if (before is null || before.VendorName != name || before.LocationId != place)
        {
            var written = await WriteAsync(call, before, before is null ? null : before with { VendorName = name, LocationId = place }, () => (id, name, type, place), ct).ConfigureAwait(false);
            if (!written.IsSuccess)
            {
                return written.Error;
            }
        }

        var device = _devices.Find(script, id);
        if (device is null)
        {
            return Error.Unavailable(ScriptErrors.ApiNotConfirmed);
        }

        // Once defined it can be reached, until the script says otherwise; also when the first time did not get through.
        if (!states.Get(device.Id.Value).TryGetValue(out var state, out _) || state.Health.Connectivity == Connectivity.Unknown)
        {
            var server = _devices.ServerOf(script)!;
            var told = await ReportAsync(call, [Online(call, server), Health(call, device, Connectivity.Online)], ct).ConfigureAwait(false);
            if (!told.IsSuccess)
            {
                return told;
            }
        }

        return ScriptJson.Write(DevicesArea.Describe(device, registry, types));
    }

    private async Task<Result> WriteAsync(ScriptCall call, Device? before, Device? changed, Func<(string Id, string Name, TypeRef Type, LocationId Place)> wanted, CancellationToken ct)
    {
        var script = call.Call.ScriptId;
        var server = _devices.ServerOf(script);
        if (before is null && server is not null && _devices.Of(server.Id).Count >= MaxDevices)
        {
            return Result.Failure(Limit(call, _changes, ScriptErrors.LimitDevices, MaxDevices));
        }

        var (id, name, type, place) = wanted();
        if (before is null && await LicenceRefusalAsync(type, ct).ConfigureAwait(false) is { } licensed)
        {
            return Result.Failure(licensed);
        }

        if (!_changes.Begin(script, 1, int.MaxValue).TryGetValue(out var running, out _))
        {
            return Result.Failure(Limit(call, _changes, ScriptErrors.LimitDeviceChanges, ChangesPerMinute));
        }

        using (running)
        {
            // Version 0: it must be new. One that this node has not read yet is found by the next attempt.
            List<RegistryChange> changes = [];
            if (server is null)
            {
                server = _devices.NewServer(script, call.Call.ScriptKey);
                changes.Add(new RegistryChange.UpsertServer(server, 0));
            }
            else if (server.VendorName != call.Call.ScriptKey)
            {
                changes.Add(new RegistryChange.UpsertServer(server with { VendorName = call.Call.ScriptKey }, server.Version));
            }

            var device = changed ?? ScriptDevices.NewDevice(script, server.Id, id, name, type, place);
            changes.Add(new RegistryChange.UpsertDevice(device, before?.Version ?? 0));
            var written = await ApplyAsync(script, changes, ct).ConfigureAwait(false);
            if (written.IsSuccess)
            {
                Audit(call, "scripts.deviceDefined", device.Id, new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["device"] = id, ["name"] = name, ["type"] = device.Type.Id.Value, ["location"] = place.Value,
                });
            }

            return written;
        }
    }

    private async Task<Result<string>> RemoveAsync(ScriptCall call, CancellationToken ct)
    {
        var id = call.Arguments[0].GetString()!;
        if (_devices.Find(call.Call.ScriptId, id) is not { } device)
        {
            return "null";
        }

        if (Refusal(call, device.LocationId) is { } refused)
        {
            return refused;
        }

        if (!_changes.Begin(call.Call.ScriptId, 1, int.MaxValue).TryGetValue(out var running, out _))
        {
            return Limit(call, _changes, ScriptErrors.LimitDeviceChanges, ChangesPerMinute);
        }

        using (running)
        {
            var removed = await ApplyAsync(call.Call.ScriptId, [new RegistryChange.DeleteDevice(device.Id, DeleteChildren: false)], ct).ConfigureAwait(false);
            if (!removed.IsSuccess && removed.Error.Kind != ErrorKind.NotFound)
            {
                return removed.Error;
            }

            Audit(call, "scripts.deviceRemoved", device.Id, new Dictionary<string, object>(StringComparer.Ordinal) { ["device"] = id, ["type"] = device.Type.Id.Value });
            return "null";
        }
    }

    private async Task<Result<string>> SetAsync(ScriptCall call, CancellationToken ct)
    {
        if (!Own(call).TryGetValue(out var device, out var refused))
        {
            return refused;
        }

        // Whether it can be reached is said with health().
        var path = call.Arguments[1].GetString()!;
        if (!types.Get(device.Type).TryGetValue(out var type, out _) || !PropertyPath.Parse(path).TryGetValue(out var property, out _)
            || !type.Properties.TryGetValue(property, out var definition) || property.Capability.Value == "health")
        {
            return SiteNames.NotFound(path);
        }

        return Value(call.Arguments[2], definition.ValueType) is not { } value
            ? Error.Validation(ScriptErrors.ApiInvalidArguments, [CommonErrors.InvalidFormatAt("/2", definition.ValueType)])
            : await ReportAsync(call, [Said(call, device) with { Kind = ObservationKind.Property, Property = property, Value = value }], ct, counts: true).ConfigureAwait(false);
    }

    private async Task<Result<string>> HealthAsync(ScriptCall call, CancellationToken ct) => !Own(call).TryGetValue(out var device, out var refused) ? refused
        : await ReportAsync(call, [Health(call, device, Enum.Parse<Connectivity>(call.Arguments[1].GetString()!, ignoreCase: true))], ct, counts: true).ConfigureAwait(false);

    /// <summary>The device a call names, if it is one of the script and the identity has the right where it is.</summary>
    private Result<Device> Own(ScriptCall call)
    {
        var id = call.Arguments[0].GetString()!;
        return _devices.Find(call.Call.ScriptId, id) is not { } device ? SiteNames.NotFound(id)
            : Refusal(call, device.LocationId) is { } refused ? refused
            : device;
    }

    /// <summary>It is done when the log has it. The records carry the script: what starts because of them counts in the chain (SCR §8).</summary>
    private async Task<Result<string>> ReportAsync(ScriptCall call, IReadOnlyList<Observation> said, CancellationToken ct, bool counts = false)
    {
        IDisposable? running = null;
        if (counts && !_values.Begin(call.Call.ScriptId, 1, int.MaxValue).TryGetValue(out running, out _))
        {
            return Limit(call, _values, ScriptErrors.LimitDeviceValues, ValuesPerMinute);
        }

        using (running)
        {
            return await LogAnswers.AskAsync(
                async c => (await ingest.IngestAsync(said, c).ConfigureAwait(false)).Rejected is { Count: > 0 } rejected ? rejected[0].Error : Result.Success("null"), e => e, time, ct).ConfigureAwait(false);
        }
    }

    private static Observation Said(ScriptCall call, Device device) => new()
    {
        Id = Guid.CreateVersion7(), Kind = ObservationKind.Health, Device = device.Id, Connection = ScriptDevices.ConnectionOf(call.Call.ScriptId), Script = call.Cause,
    };

    private static Observation Health(ScriptCall call, Device device, Connectivity connectivity) => Said(call, device) with { Health = new HealthReport(connectivity, [], null) };

    private static Observation Online(ScriptCall call, Server server) => new()
    {
        Id = Guid.CreateVersion7(), Kind = ObservationKind.Health, Server = server.Id, Connection = server.ConnectionId, Health = new HealthReport(Connectivity.Online, [], null), Script = call.Cause,
    };

    /// <summary>A place the identity may see or have devices in: one it may only see is named and refused.</summary>
    private async Task<Result<LocationId>> PlaceAsync(ScriptCall call, string text, CancellationToken ct)
    {
        if (!names.Location(text, await call.Identity.GetVisibleScopeAsync(_virtual, ct).ConfigureAwait(false)).TryGetValue(out var place, out var error)
            && !names.Location(text, await call.Identity.GetVisibleScopeAsync(_view, ct).ConfigureAwait(false)).TryGetValue(out place, out _))
        {
            return error;
        }

        return Refusal(call, place) is { } refused ? refused : place;
    }

    /// <summary>The right for the place and everything in it: one for some of its devices says nothing about a new one.</summary>
    private Error? Refusal(ScriptCall call, LocationId place) =>
        rights.Authorize(call.Identity.UserId, _virtual, new AuthorizationTarget.WholeLocation(place), time.GetUtcNow()).Allowed
            ? null : Error.Forbidden(ScriptErrors.ApiForbidden, ("permission", _virtual.Value));

    private Result<TypeRef> Type(string text) => types.List(new TypeQuery(Role: TypeRole.Device)).Where(t => t.Ref.Id.Value == text).MaxBy(t => t.Ref.Version) is { } type
        ? type.Ref : SiteNames.NotFound(text);

    /// <summary>A device counts for the licence by its type, as any other one (LIC §6): the same question as for a device that a person adds.</summary>
    private async Task<Error?> LicenceRefusalAsync(TypeRef type, CancellationToken ct)
    {
        if (licence is null)
        {
            return null;
        }

        var content = JsonSerializer.SerializeToElement(new Dictionary<string, string>(StringComparer.Ordinal) { ["type"] = type.ToString() });
        var problems = await licence.ProjectAsync([new DraftEntry(Guid.NewGuid(), new ConfigObjectRef("registry.device", Guid.NewGuid()), EntryOperation.Create, null, content, default)], Nothing.Instance, ct)
            .ConfigureAwait(false);
        return problems.FirstOrDefault(p => p.Severity == ProblemSeverity.Error) is { } problem ? Error.Create(ErrorKind.Unprocessable, problem.Code, [.. problem.Args.Select(a => (a.Key, a.Value))]) : null;
    }

    private Task<Result> ApplyAsync(Guid script, IReadOnlyList<RegistryChange> changes, CancellationToken ct) =>
        writer.ApplyAsync(new RegistryChangeBatch(changes), new ChangeContext(null, ScriptServers.OriginOf(ScriptDevices.ConnectionOf(script))), ct);

    private Error Limit(ScriptCall call, CallRates rates, string code, int max)
    {
        if (rates.Tells(call.Call.ScriptId))
        {
            ScriptingLog.LimitBreached(logger, call.Call.ScriptKey, code);
        }

        return Error.Create(ErrorKind.TooManyRequests, code, ("max", max));
    }

    private void Audit(ScriptCall call, string action, DeviceId device, Dictionary<string, object> details)
    {
        if (!_audit.IsActive)
        {
            return;
        }

        var script = call.Call.ScriptId;
        details["runsAs"] = call.Identity.UserId.Value;
        if (call.Call.Run is { } run)
        {
            details["scriptRun"] = run.Id.Value;
        }

        var id = Guid.CreateVersion7();
        _audit.Add(new AuditRecord(new AuditAction(action), AuditOutcome.Success, new AuditActor(ActorKind.Script, script, script.ToString("D"), null, null, null, null),
            [new AuditObjectRef("registry.device", device.Value)], null, JsonSerializer.SerializeToElement(details), AuditSeverity.Normal, null, time.GetUtcNow(), id));
    }

    /// <summary>A value in the kind the property has: the opposite of <see cref="ScriptJson.Plain"/>. Whether it fits is checked where all values are (PIP §6.2).</summary>
    private static WpValue? Value(JsonElement value, string type)
    {
        return (type, value.ValueKind) switch
        {
            ("timestamp", JsonValueKind.String) => DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? WpValue.Timestamp(at.ToUniversalTime()) : null,
            ("duration", JsonValueKind.Number) => value.TryGetDouble(out var seconds) && Math.Abs(seconds) < TimeSpan.MaxValue.TotalSeconds ? WpValue.Duration(TimeSpan.FromSeconds(seconds)) : null,
            (_, JsonValueKind.True or JsonValueKind.False) => WpValue.Bool(value.GetBoolean()),
            (_, JsonValueKind.String) => WpValue.String(value.GetString()!),
            (_, JsonValueKind.Number) => value.TryGetInt64(out var whole) ? WpValue.Int(whole) : value.TryGetDecimal(out var number) ? WpValue.Decimal(number) : null,
            _ => null,
        };
    }

    /// <summary>A draft with nothing in it.</summary>
    private sealed class Nothing : IDraftView
    {
        public static readonly Nothing Instance = new();

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => ValueTask.FromResult(new DraftObjectState(DraftObjectSource.Missing, null, null));
    }
}
