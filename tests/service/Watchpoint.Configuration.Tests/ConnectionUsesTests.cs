using System.Runtime.CompilerServices;
using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Validation;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Xunit;
using static Watchpoint.Configuration.Tests.ConfigHarness;

namespace Watchpoint.Configuration.Tests;

/// <summary>What names the devices of a connection, before it is deleted (spec IRT §7.1; #894).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class ConnectionUsesTests
{
    private static readonly ServerId _server = ServerId.New();
    private static readonly DeviceId _device = DeviceId.New();

    [Fact]
    public async Task CFG_U_176_All_that_names_a_device_of_the_connection_counts_and_only_what_the_reader_may_see_is_named()
    {
        var h = new ConfigHarness(registerModuleTypes: false, extra:
        [
            new Naming("test.rule", "Test", "config.alarms.view", hard: [_device.Value]),
            new Naming("test.map", "Test", "config.synoptics.view", soft: [_server.Value]),
            new Naming("test.hidden", "Test", "config.rights.view", soft: [_device.Value]),
            new Naming("test.other", "Test", "config.alarms.view", hard: [Guid.NewGuid()]),
            new Naming("test.registry", "Registry", "config.registry.view", hard: [_device.Value]), // goes too
        ]);
        h.Authorizer.Denied.Add((Alice, "config.rights.view"));

        var uses = await new ConnectionUsesFinder(h.Types, h.Authorizer).FindAsync([_server], [_device], Alice, TestContext.Current.CancellationToken);

        uses.Count.ShouldBe(3);
        uses.Shown.Select(u => (u.Kind, u.Name)).ShouldBe([("test.map", "test.map"), ("test.rule", "test.rule")], ignoreOrder: true);
    }

    [Fact]
    public async Task CFG_U_188_A_script_stays_while_something_names_a_device_it_defines()
    {
        var script = Guid.NewGuid();
        var version = new SemVersion(1, 0, 0);
        var place = LocationId.New();
        var registry = new DoorRegistry
        {
            Servers = [new Server(_server, new TypeRef(TypeId.FromTrusted("virtual.server"), version), ConnectionId.From(script), null, "script", null, "counter", place, [], new Dictionary<string, WpValue>(), true, false, 1)],
            Devices = [new Device(_device, new TypeRef(TypeId.FromTrusted("generic.analog-input"), version), _server, null, "count", null, "Count", place, [], new Dictionary<string, WpValue>(),
                new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, default, 1)],
        };
        var rule = new Naming("test.rule", "Test", "config.alarms.view", hard: [_device.Value]);
        var map = new Naming("test.map", "Test", "config.synoptics.view", soft: [_device.Value]);
        var h = new ConfigHarness(registerModuleTypes: false, extra: [rule, map, new Naming("test.other", "Test", "config.alarms.view", hard: [Guid.NewGuid()]), new Naming("test.link", "Registry", "config.registry.view", hard: [_device.Value])]);
        var rules = new ScriptDeviceRules(registry, h.Types);
        var ct = TestContext.Current.CancellationToken;
        DraftEntry Entry(string type, Guid id, EntryOperation operation, string? content = null) =>
            new(Guid.NewGuid(), new ConfigObjectRef(type, id), operation, 1, content is null ? null : Doc(content), default);
        Task<IReadOnlyList<Problem>> Check(DraftEntry entry, params DraftEntry[] others) => rules.ValidateAsync(entry, new DraftView(h.Types, [entry, .. others]), ct).AsTask();
        var delete = Entry("scripts.script", script, EntryOperation.Delete);

        var problem = (await Check(delete)).ShouldHaveSingleItem();
        (problem.Code, problem.Severity, problem.Args["count"]).ShouldBe(("scr.virtual.in_use", ProblemSeverity.Error, 2));

        // What the same draft deletes or changes counts as it will be.
        (await Check(delete, Entry("test.rule", rule.Id, EntryOperation.Delete))).Single().Args["count"].ShouldBe(1);
        (await Check(delete, Entry("test.rule", rule.Id, EntryOperation.Delete), Entry("test.map", map.Id, EntryOperation.Delete))).ShouldBeEmpty();
        (await Check(delete, Entry("test.rule", rule.Id, EntryOperation.Update, "{}"), Entry("test.map", map.Id, EntryOperation.Delete))).Single().Args["count"].ShouldBe(1);

        (await Check(Entry("scripts.script", script, EntryOperation.Update, "{}"))).ShouldBeEmpty();
        (await Check(Entry("scripts.script", Guid.NewGuid(), EntryOperation.Delete))).ShouldBeEmpty();
    }

    private sealed class Naming(string type, string module, string permission, Guid[]? hard = null, Guid[]? soft = null) : IConfigurableObjectType
    {
        public Guid Id { get; } = Guid.NewGuid();

        public string Type => type;

        public string Module => module;

        public JsonElement? Schema => null;

        public bool SupportsSoftLock => false;

        public bool Tabular => false;

        public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted(permission);

        public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => Task.FromResult<ConfigDocument?>(null);

        public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return new ConfigDocument(new ConfigObjectRef(type, Id), 1, Doc($$"""{ "name": { "default": "{{type}}" } }"""));
        }

        public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<Problem>>([]);

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => Refs(hard);

        public IReadOnlyList<ConfigObjectRef> GetSoftReferences(JsonElement content) => Refs(soft);

        private static List<ConfigObjectRef> Refs(Guid[]? ids) => [.. (ids ?? []).Select(i => new ConfigObjectRef(i == _server.Value ? "registry.server" : "registry.device", i))];
    }
}
