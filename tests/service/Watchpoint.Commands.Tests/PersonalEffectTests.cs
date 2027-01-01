using System.Text.Json;
using Shouldly;
using Watchpoint.Commands.Internal.Verification;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.State.Contracts;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>What the verification observes goes into the record of the command, without personal data (spec MOD §4.6).</summary>
public sealed class PersonalEffectTests
{
    [Fact]
    public void CMD_U_162_What_is_observed_after_a_command_has_no_personal_data()
    {
        static ParameterSchema Members(string json) => new(JsonSerializer.SerializeToElement(JsonDocument.Parse(json)));
        var path = PropertyPath.FromTrusted("accessEvents.lastAccess");
        var granted = EventPath.FromTrusted("accessEvents.granted");
        var catalog = new FakeTypes();
        var door = CommandsHarness.DoorType with
        {
            Events = new Dictionary<EventPath, EventDefinition> { [granted] = new(granted, Severity.Normal, Members("{}"), ["holderName"]) },
            Properties = new Dictionary<PropertyPath, PropertyDefinition>
            {
                [path] = new(path, "object", [], null, null, null, null, null, Members("""{"properties":{"result":{"type":"string"},"holderName":{"type":"string"}}}"""), false,
                    new HistoryPolicy("all"), null, null, null),
            },
        };
        catalog.Types[door.Ref] = door;
        var access = WpValue.Object(JsonSerializer.SerializeToElement(new { result = "granted", holderName = "Ann Example" }));

        var state = new StateReaderView(new OneState(door.Ref, path, access), new PersonalData(catalog));

        state.Current(DeviceId.New(), path).ShouldBe(access, "the effect is looked for in the whole value");
        state.ToRecord(DeviceId.New(), path, access).TryAsObject(out var members).ShouldBeTrue();
        members.EnumerateObject().Select(m => m.Name).ShouldBe(["result"]);
    }

    private sealed class OneState(TypeRef type, PropertyPath path, WpValue value) : IStateReader
    {
        public long CurrentSequence => 1;

        public Result<DeviceState> Get(Guid entityId) => new DeviceState(entityId, EntityKind.Device, type,
            new Dictionary<PropertyPath, PropertyState> { [path] = new(path, value, Quality.Good, null, DateTimeOffset.UnixEpoch, null, 1, null) }, HealthState.Unknown,
            new StateSummary(OverallState.Normal, OverallState.Normal, null, new Dictionary<PropertyPath, Severity>()), false, new Dictionary<EventPath, LastEvent>(), 1,
            DateTimeOffset.UnixEpoch);

        public IReadOnlyList<DeviceState> GetMany(IReadOnlyCollection<Guid> entityIds) => throw new NotSupportedException();

        public Result<Page<DeviceState>> Query(StateQuery query, PageRequest page) => throw new NotSupportedException();
    }
}
