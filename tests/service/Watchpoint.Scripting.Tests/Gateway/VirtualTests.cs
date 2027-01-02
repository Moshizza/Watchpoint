using System.Collections.Concurrent;
using System.Text.Json;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>The devices that scripts define (SCR §8 <i>Virtual devices</i>).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCR")]
public sealed class VirtualTests : IAsyncLifetime
{
    private const string Define = "virtual.define";
    private const string Set = "virtual.set";
    private const string Number = "measurement.value";

    private readonly PlaceRights _rights = new();
    private readonly FakeIngest _ingest = new();
    private readonly FakeQuota _quota = new();
    private readonly AuditList _audit = new();
    private readonly FakeLogger<VirtualArea> _log = new();
    private readonly SiteHarness _site;
    private readonly VirtualArea _area;

    public VirtualTests()
    {
        // The area needs the registry of the site, which is made with it.
        var later = new Later(() => _area!);
        _site = new SiteHarness(later);
        _area = new VirtualArea(_site.Registry, _site.Registry, _ingest, _site.States, _site.Types, _rights, new SiteNames(_site.Registry), _site.Time, _log, _quota, _audit);
        _rights.Places.UnionWith([_site.FloorA, _site.FloorB]);
        _site.Rights.Scopes[(_site.Robot, "devices.virtual.script")] = new FakeRights.Some(null, new HashSet<LocationId> { _site.FloorA, _site.FloorB });
    }

    private ConnectionId Connection => ConnectionId.From(_site.Script);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _area.DisposeAsync();
        _site.Dispose();
    }

    private object Counter(string id = "people", string name = "People", string type = "generic.analog-input", object? location = null) =>
        new { id, name, type, location = location ?? _site.FloorA.Value };

    private Device Stored(string id = "people")
    {
        var server = _site.Registry.GetServersOfConnection(Connection).ShouldHaveSingleItem();
        return _site.Registry.FindDeviceByNativeId(server.Id, id).Value;
    }

    [Fact]
    public async Task SCR_U_162_A_device_is_defined_once_and_follows_what_the_script_says()
    {
        var run = new ScriptRun(ScriptRunId.New(), 3);
        _site.States.Connectivity = Connectivity.Unknown;
        var answer = await _site.DispatchAsync(new ScriptApiCall(_site.Script, "doors", 1, _site.Robot, "1", Define, JsonSerializer.Serialize(new[] { Counter() })) { Run = run });
        var told = JsonDocument.Parse(answer.Value).RootElement;
        var device = Stored();
        (told.GetProperty("id").GetGuid(), told.GetProperty("name").GetString(), told.GetProperty("type").GetString()).ShouldBe((device.Id.Value, "People", "generic.analog-input"));
        (device.NativeId, device.LocationId, device.DisplayName).ShouldBe(("people", _site.FloorA, null));
        var written = _site.Registry.Written.ShouldHaveSingleItem();
        (written.Context.Origin, written.Batch.Changes.Count).ShouldBe((ScriptServers.OriginOf(Connection), 2));

        // It can be reached at once, and what is said of it names the script.
        _ingest.Said.Select(o => (o.Server is not null, o.Device, o.Health!.Connectivity)).ShouldBe([(true, null, Connectivity.Online), (false, device.Id, Connectivity.Online)]);
        _ingest.Said.ShouldAllBe(o => o.Connection == Connection && o.Script == new ScriptCause(ScriptId.From(_site.Script), run.Id, 3));

        // The same again writes nothing and says nothing, also after the script said that it is offline; another name or place does, and the name a person gave stays.
        _site.States.Connectivity = Connectivity.Offline;
        await _site.AnswerAsync(Define, Counter());
        (_site.Registry.Written.Count, _ingest.Said.Count).ShouldBe((1, 2));
        _site.Registry.Change(device.Id, d => d with { DisplayName = new LocalizedName("Visitors", new Dictionary<string, string>()) });
        (await _site.AnswerAsync(Define, Counter(name: "Persons", location: _site.FloorB.Value))).GetProperty("name").GetString().ShouldBe("Visitors");
        var moved = Stored();
        (moved.Id, moved.VendorName, moved.LocationId, moved.DisplayName!.Default).ShouldBe((device.Id, "Persons", _site.FloorB, "Visitors"));

        await _area.DisposeAsync();
        _audit.Records.Select(r => r.Action.Value).ShouldBe(["scripts.deviceDefined", "scripts.deviceDefined"]);
        var record = _audit.Records[0];
        (record.Actor.Kind, record.Actor.Id, record.Objects.Single().Id).ShouldBe((ActorKind.Script, _site.Script, device.Id.Value));
        record.Details!.Value.GetProperty("scriptRun").GetGuid().ShouldBe(run.Id.Value);
        record.Details.Value.GetProperty("runsAs").GetGuid().ShouldBe(_site.Robot.Value);
    }

    [Fact]
    public async Task SCR_U_163_A_device_made_again_is_the_same_one_and_another_type_is_another_one()
    {
        await _site.AnswerAsync(Define, Counter());
        var (first, server) = (Stored().Id, Stored().ServerId);
        var refused = await _site.RefusalAsync(Define, Counter(type: "generic.binary-input"));
        (refused.Code.Value, refused.Args["type"]).ShouldBe((ScriptErrors.VirtualOtherType, "generic.analog-input"));

        await _site.AnswerAsync("virtual.remove", "people");
        await _site.AnswerAsync("virtual.remove", "people");
        _site.Registry.FindDeviceByNativeId(server, "people").IsSuccess.ShouldBeFalse();
        await _site.AnswerAsync(Define, Counter(type: "generic.binary-input"));
        Stored().Id.ShouldNotBe(first);
        await _site.AnswerAsync("virtual.remove", "people");
        await _site.AnswerAsync(Define, Counter());
        Stored().Id.ShouldBe(first, "rules and history that name it fit again");

        // Another script has its own one under the same id.
        var another = Guid.NewGuid();
        await _site.DispatchAsync(new ScriptApiCall(another, "lights", 1, _site.Robot, "1", Define, JsonSerializer.Serialize(new[] { Counter() })));
        var theirs = _site.Registry.FindDeviceByNativeId(_site.Registry.GetServersOfConnection(ConnectionId.From(another)).Single().Id, "people").Value;
        theirs.Id.ShouldNotBe(first);
        await _site.AnswerAsync("virtual.remove", "people");
        _site.Registry.GetDevice(theirs.Id).IsSuccess.ShouldBeTrue();
        await _area.DisposeAsync();
        _audit.Records.Count(r => r.Action.Value == "scripts.deviceRemoved").ShouldBe(3, "what is not there is not removed");
    }

    [Fact]
    public async Task SCR_U_164_The_right_is_asked_at_every_call_for_the_place_of_the_device()
    {
        async Task<(string, object?)> Said(string method, params object?[] arguments) => await _site.RefusalAsync(method, arguments) is var e ? (e.Code.Value, e.Args.GetValueOrDefault("name")) : default;
        await _site.AnswerAsync(Define, Counter());
        var changes = _site.Registry.Written.Count;
        var said = _ingest.Said.Count;

        // A place it may neither define in nor see does not exist for it; one it only sees is refused.
        var both = _site.Rights.Scopes[(_site.Robot, "devices.virtual.script")];
        _site.Rights.Scopes[(_site.Robot, "devices.virtual.script")] = new FakeRights.Some(null, new HashSet<LocationId> { _site.FloorA });
        (await Said(Define, Counter("b", location: _site.BuildingB.Value))).ShouldBe((ScriptErrors.ApiNotFound, _site.BuildingB.Value.ToString()));
        _site.Rights.Scopes[(_site.Robot, "devices.virtual.script")] = both;
        _site.Rights.Scopes[(_site.Robot, "operate.devices.view")] = new FakeRights.Some(null, new HashSet<LocationId> { _site.BuildingB });
        (await Said(Define, Counter("b", location: _site.BuildingB.Value))).Item1.ShouldBe(ScriptErrors.ApiForbidden);

        // Neither out of a place without the right, nor into one; and nothing of a device there.
        _rights.Places.Remove(_site.FloorB);
        (await Said(Define, Counter(location: _site.FloorB.Value))).Item1.ShouldBe(ScriptErrors.ApiForbidden);
        _rights.Places.Add(_site.FloorB);
        _rights.Places.Remove(_site.FloorA);
        (await Said(Define, Counter(location: _site.FloorB.Value))).Item1.ShouldBe(ScriptErrors.ApiForbidden);
        (await Said(Define, Counter())).Item1.ShouldBe(ScriptErrors.ApiForbidden);
        (await Said(Set, "people", Number, 1)).Item1.ShouldBe(ScriptErrors.ApiForbidden);
        (await Said("virtual.health", "people", "offline")).Item1.ShouldBe(ScriptErrors.ApiForbidden);
        (await Said("virtual.remove", "people")).Item1.ShouldBe(ScriptErrors.ApiForbidden);

        // Devices of others are not there, whatever their rights.
        (await Said(Set, _site.DoorA.Value.ToString(), "lockable.lockState", "locked")).Item1.ShouldBe(ScriptErrors.ApiNotFound);
        (await Said("virtual.health", "door", "offline")).ShouldBe((ScriptErrors.ApiNotFound, "door"));
        (_site.Registry.Written.Count, _ingest.Said.Count).ShouldBe((changes, said));
    }

    [Fact]
    public async Task SCR_U_165_Values_fit_the_type_and_are_said_to_the_log()
    {
        await _site.AnswerAsync(Define, Counter());
        await _site.AnswerAsync(Define, Counter("door", type: "ac.door"));
        _ingest.Said.Clear();
        await _site.AnswerAsync(Set, "people", Number, 12);
        await _site.AnswerAsync(Set, "people", Number, 12.5);
        await _site.AnswerAsync(Set, "door", "lockable.lockState", "locked");
        await _site.AnswerAsync("virtual.health", "people", "degraded");
        _ingest.Said.Take(3).Select(o => o.Value).ShouldBe([WpValue.Int(12), WpValue.Decimal(12.5m), WpValue.String("locked")]);
        (_ingest.Said[3].Kind, _ingest.Said[3].Health!.Connectivity).ShouldBe((ObservationKind.Health, Connectivity.Degraded));
        _ingest.Said.ShouldAllBe(o => o.Script != null);

        foreach (var (property, value, code) in new (string, object?, string)[]
        {
            ("measurement.other", 1, ScriptErrors.ApiNotFound), ("health.connectivity", "online", ScriptErrors.ApiNotFound), ("x", 1, ScriptErrors.ApiNotFound),
            (Number, null, ScriptErrors.ApiInvalidArguments), (Number, new { a = 1 }, ScriptErrors.ApiInvalidArguments),
        })
        {
            (await _site.RefusalAsync(Set, "people", property, value)).Code.Value.ShouldBe(code, property);
        }

        _ingest.Said.Count.ShouldBe(4);

        // What the log refuses for good is told; what it could not take for a moment is asked again with the same id.
        _ingest.Refusals.Enqueue(Error.Create(ErrorKind.Validation, "model.value.type_mismatch"));
        (await _site.RefusalAsync(Set, "people", Number, "many")).Code.Value.ShouldBe("model.value.type_mismatch");
        _ingest.Said.Clear();
        _ingest.Refusals.Enqueue(PipelineErrors.OperationNotTaken());
        var setting = _site.AnswerAsync(Set, "people", Number, 13);
        while (!setting.IsCompleted)
        {
            _site.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        await setting;
        _ingest.Said.Count.ShouldBe(2);
        _ingest.Said[0].Id.ShouldBe(_ingest.Said[1].Id);
    }

    [Fact]
    public async Task SCR_U_166_Devices_changes_and_values_are_limited_each_on_its_own()
    {
        for (var i = 0; i < VirtualArea.ChangesPerMinute; i++)
        {
            await _site.AnswerAsync(Define, Counter($"d{i}"));
        }

        var refused = await _site.RefusalAsync(Define, Counter("more"));
        (refused.Code.Value, refused.Args["max"]).ShouldBe((ScriptErrors.LimitDeviceChanges, VirtualArea.ChangesPerMinute));
        (await _site.RefusalAsync("virtual.remove", "d1")).Code.Value.ShouldBe(ScriptErrors.LimitDeviceChanges);
        await _site.AnswerAsync(Define, Counter("d1"));
        _log.Entries.ShouldHaveSingleItem();

        for (var i = VirtualArea.ChangesPerMinute; i < VirtualArea.MaxDevices; i++)
        {
            _site.Time.Advance(TimeSpan.FromSeconds(1));
            await _site.AnswerAsync(Define, Counter($"d{i}"));
        }

        _site.Time.Advance(TimeSpan.FromMinutes(1));
        (await _site.RefusalAsync(Define, Counter("more"))).Code.Value.ShouldBe(ScriptErrors.LimitDevices);
        await _site.AnswerAsync("virtual.remove", "d1");
        await _site.AnswerAsync(Define, Counter("more"));

        _site.Time.Advance(TimeSpan.FromMinutes(1));
        for (var i = 0; i < VirtualArea.ValuesPerMinute; i++)
        {
            await _site.AnswerAsync(Set, "d2", Number, i);
        }

        (await _site.RefusalAsync("virtual.health", "d2", "offline")).Code.Value.ShouldBe(ScriptErrors.LimitDeviceValues);
        (await _site.RefusalAsync(Set, "d2", Number, 1)).Code.Value.ShouldBe(ScriptErrors.LimitDeviceValues);
        _log.Entries.Count.ShouldBe(3);
    }

    [Fact]
    public async Task SCR_U_167_A_device_counts_for_the_licence_by_its_type()
    {
        _quota.Refusal = new Problem(ProblemSeverity.Error, "config.licence.quota_exceeded", new Dictionary<string, object?> { ["max"] = 10 }, null, null, []);
        var refused = await _site.RefusalAsync(Define, Counter(type: "ac.door"));
        (refused.Code.Value, refused.Args["max"]).ShouldBe(("config.licence.quota_exceeded", 10));
        _site.Registry.Written.ShouldBeEmpty();
        var asked = _quota.Asked.ShouldHaveSingleItem();
        (asked.Ref.Type, asked.Operation, asked.Content!.Value.GetProperty("type").GetString()).ShouldBe(("registry.device", EntryOperation.Create, "ac.door@1.0.0"));

        // What is there stays usable.
        _quota.Refusal = null;
        await _site.AnswerAsync(Define, Counter(type: "ac.door"));
        _quota.Refusal = new Problem(ProblemSeverity.Error, "config.licence.restricted", new Dictionary<string, object?>(), null, null, []);
        await _site.AnswerAsync(Define, Counter(name: "Door", type: "ac.door"));
        _quota.Asked.Count.ShouldBe(2);
    }

    [Fact]
    public async Task SCR_U_168_A_change_that_somebody_overtook_is_made_again_and_a_script_that_is_gone_defines_nothing()
    {
        var conflicts = 1;
        _site.Registry.Refusing = () => conflicts-- > 0 ? RegistryErrors.VersionConflict("registry.device", "x", 2, 1) : null;
        await _site.AnswerAsync(Define, Counter());
        _site.Registry.Refusing = () => RegistryErrors.ConnectionNotFound(Connection);
        (await _site.RefusalAsync(Define, Counter("more"))).Code.Value.ShouldBe("registry.connection.not_found");

        // A server or a container is no device.
        _site.Registry.Refusing = () => null;
        (await _site.RefusalAsync(Define, Counter("srv", type: "virtual.server"))).Code.Value.ShouldBe(ScriptErrors.ApiNotFound);
        (await _site.RefusalAsync(Define, Counter("srv", type: "no.such"))).Code.Value.ShouldBe(ScriptErrors.ApiNotFound);
    }

    private sealed class Later(Func<VirtualArea> area) : IScriptApiArea
    {
        public IReadOnlyList<ScriptApiMethod> Methods =>
            [.. new[] { Define, Set, "virtual.health", "virtual.remove" }.Select(n => new ScriptApiMethod(n, (call, ct) => area().Methods.Single(m => m.Name == n).Run(call, ct)))];
    }

    /// <summary>The places where the identity may define devices.</summary>
    private sealed class PlaceRights : IRightsEvaluator
    {
        public HashSet<LocationId> Places { get; } = [];

        public bool HasPermission(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

        public AuthorizationDecision Authorize(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now, Identity.Contracts.ClientKind? client = null) =>
            new(permission.Value == "devices.virtual.script" && target is AuthorizationTarget.WholeLocation place && Places.Contains(place.Id), new GrantConstraints(), null);

        public Rights.Contracts.IVisibleScope GetVisibleScope(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

        public IReadOnlyList<PriorityScope> GetPriorityScopes(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

        public IReadOnlyList<GrantExplanation> Explain(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now) => throw new NotSupportedException();
    }

    private sealed class FakeQuota : ILicenceProjection
    {
        public Problem? Refusal { get; set; }

        public List<DraftEntry> Asked { get; } = [];

        public ValueTask<IReadOnlyList<Problem>> ProjectAsync(IReadOnlyList<DraftEntry> entries, IDraftView view, CancellationToken ct)
        {
            Asked.AddRange(entries);
            return ValueTask.FromResult<IReadOnlyList<Problem>>(Refusal is { } p ? [p] : []);
        }
    }

    internal sealed class AuditList : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        /// <summary>Gets or sets what writing fails with.</summary>
        public Exception? Fault { get; set; }

        public int Refused { get; private set; }

        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            if (Fault is { } fault)
            {
                Refused++;
                throw fault;
            }

            Records.Add(record);
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>What was said to the log.</summary>
internal sealed class FakeIngest : IObservationIngest
{
    public List<Observation> Said { get; } = [];

    /// <summary>Gets the refusals of the next calls.</summary>
    public ConcurrentQueue<Error> Refusals { get; } = new();

    public ValueTask<IngestResult> IngestAsync(IReadOnlyList<Observation> batch, CancellationToken ct)
    {
        lock (Said)
        {
            Said.AddRange(batch);
        }

        return ValueTask.FromResult(Refusals.TryDequeue(out var error) ? new IngestResult(0, 0, 0, [.. batch.Select(o => new RejectedObservation(o.Id, error))]) : new IngestResult(batch.Count, 0, 0, []));
    }
}
