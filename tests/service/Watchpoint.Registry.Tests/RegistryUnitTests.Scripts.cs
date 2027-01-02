using System.Data.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal;
using Xunit;

namespace Watchpoint.Registry.Tests;

/// <summary>The servers of scripts and the devices there belong to their script (spec REG §6 step 1b, SCR §8).</summary>
public sealed partial class RegistryUnitTests
{
    private const string NotAllowed = "registry.connection.not_found";

    private static readonly TypeRef _virtualServer = new(TypeId.FromTrusted(ScriptServers.Type), SemVersion.Parse("1.0.0").Value);

    [Fact]
    public async Task REG_U_132_A_script_makes_its_server_and_devices_while_it_is_published()
    {
        var script = ConnectionId.New();
        var check = new ScriptCheck();
        using var writer = ScriptWriter(new ConnectionCheck { Gone = true }, check);
        var server = ScriptServer(script);
        var device = ScriptDevice(server, "count");

        check.Gone = true;
        (await writer.ApplyAsync(Batch(New(server), New(device)), By(script), Ct)).Error.Code.Value.ShouldBe(NotAllowed);
        check.Gone = false;
        (await writer.ApplyAsync(Batch(New(server), New(device)), By(script), Ct)).IsSuccess.ShouldBeTrue();
        check.Asked.ShouldBe([script, script]);

        // Without somebody who knows the scripts there are none.
        using var alone = ScriptWriter(new ConnectionCheck());
        var other = ScriptServer(ConnectionId.New());
        (await alone.ApplyAsync(Batch(New(other)), By(other.ConnectionId), Ct)).Error.Code.Value.ShouldBe(NotAllowed);

        // What is gone may always go, whether the script is still there or not.
        check.Gone = true;
        (await writer.ApplyAsync(Batch(new RegistryChange.DeleteServer(server.Id, DeleteDevices: true)), By(script), Ct)).IsSuccess.ShouldBeTrue();
        _reader.GetDevice(device.Id).IsSuccess.ShouldBeFalse();
    }

    [Theory]
    [InlineData("api")]
    [InlineData("publish:0197")]
    [InlineData("import:0197")]
    [InlineData("integration:0197")]
    [InlineData("script:another")]
    [InlineData("script:01970000-0000-7000-8000-000000000001")]
    public async Task REG_U_133_Nobody_else_makes_or_fills_the_server_of_a_script(string origin)
    {
        var script = ConnectionId.New();
        using var writer = ScriptWriter(new ConnectionCheck(), new ScriptCheck());
        var server = ScriptServer(script);
        var device = ScriptDevice(server, "count");
        await writer.ApplyAsync(Batch(New(server), New(device)), By(script), Ct);
        var elsewhere = await CreateServerAsync();
        var another = new ChangeContext(null, origin);

        foreach (var change in new RegistryChange[] { New(ScriptServer(ConnectionId.New())), New(ScriptDevice(server, "more")) })
        {
            (await writer.ApplyAsync(Batch(change), another, Ct)).Error.Code.Value.ShouldBe(NotAllowed, change.ToString());
        }

        // Neither out of it nor into it.
        var moved = _reader.GetDevice(device.Id).Value;
        (await writer.ApplyAsync(Batch(new RegistryChange.UpsertDevice(moved with { ServerId = elsewhere.Id }, moved.Version)), another, Ct)).IsSuccess.ShouldBeFalse();
        _reader.GetDevice(device.Id).Value.ServerId.ShouldBe(server.Id);
        _reader.QueryDevices(new DeviceQuery(Servers: [server.Id]), new Kernel.Paging.PageRequest(10)).Items.Count.ShouldBe(1);
    }

    [Fact]
    public async Task REG_U_134_A_script_touches_nothing_but_its_own_and_people_may_rename_what_it_has()
    {
        var script = ConnectionId.New();
        using var writer = ScriptWriter(new ConnectionCheck(), new ScriptCheck());
        var server = ScriptServer(script);
        var device = ScriptDevice(server, "count");
        await writer.ApplyAsync(Batch(New(server), New(device)), By(script), Ct);
        var foreign = await CreateServerAsync();
        var theirs = ScriptServer(ConnectionId.New());
        await writer.ApplyAsync(Batch(New(theirs), New(ScriptDevice(theirs, "count"))), By(theirs.ConnectionId), Ct);
        var revision = _reader.Revision;

        RegistryChange[] refused =
        [
            new RegistryChange.DeleteServer(foreign.Id, DeleteDevices: true),
            new RegistryChange.UpsertServer(foreign with { VendorName = "x" }, foreign.Version),
            new RegistryChange.DeleteServer(theirs.Id, DeleteDevices: true),
            new RegistryChange.DeleteDevice(_reader.FindDeviceByNativeId(theirs.Id, "count").Value.Id, DeleteChildren: false),
            New(ScriptDevice(theirs, "more")),
            New(ScriptDevice(foreign, "more")),
            new RegistryChange.DeleteLocation(Root.Id),
            New(ScriptServer(script) with { Type = _partServer, NativeId = "other" }),
        ];
        foreach (var change in refused)
        {
            (await writer.ApplyAsync(Batch(change), By(script), Ct)).Error.Code.Value.ShouldBe(NotAllowed, change.ToString());
        }

        _reader.Revision.ShouldBe(revision);
        var stored = _reader.GetDevice(device.Id).Value;
        var name = new LocalizedName("Visitors", new Dictionary<string, string>());
        (await writer.ApplyAsync(Batch(new RegistryChange.UpsertDevice(stored with { DisplayName = name, Enabled = false }, stored.Version)), _context, Ct)).IsSuccess.ShouldBeTrue();
        _reader.GetDevice(device.Id).Value.DisplayName.ShouldBe(name);
    }

    private static ChangeContext By(ConnectionId script) => new(null, ScriptServers.OriginOf(script));

    private static RegistryChangeBatch Batch(params RegistryChange[] changes) => new(changes);

    private static RegistryChange.UpsertServer New(Server server) => new(server, 0);

    private static RegistryChange.UpsertDevice New(Device device) => new(device, 0);

    private RegistryWriter ScriptWriter(params IRegistryConnectionCheck[] checks) =>
        new(_factory, _types, _values, _outbox, _clock, NullLogger<RegistryWriter>.Instance, s => _snapshot = s, () => _snapshot, _enrichmentCache, _feed, connections: checks);

    private Server ScriptServer(ConnectionId script) =>
        new(ServerId.New(), _virtualServer, script, null, "script", null, "counter", Root.Id, [], new Dictionary<string, WpValue>(), true, false, 0);

    private Device ScriptDevice(Server server, string id) => new(DeviceId.New(), new TypeRef(TypeId.FromTrusted("generic.binary-input"), SemVersion.Parse("1.0.0").Value), server.Id, null, id, null, id,
        Root.Id, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, default, 0);

    private async Task<Server> CreateServerAsync()
    {
        var server = ScriptServer(ConnectionId.New()) with { Type = _partServer, NativeId = "srv" };
        (await _writer.ApplyAsync(Batch(New(server)), _context, Ct)).IsSuccess.ShouldBeTrue();
        return _reader.GetServer(server.Id).Value;
    }

    private sealed class ScriptCheck : IRegistryConnectionCheck
    {
        public bool Gone { get; set; }

        public List<ConnectionId> Asked { get; } = [];

        public bool Answers(string origin) => ScriptServers.OwnerOf(origin) is not null;

        public Task<ConnectionId?> FindMissingAsync(IReadOnlyCollection<ConnectionId> ids, DbConnection connection, DbTransaction transaction, CancellationToken ct)
        {
            Asked.AddRange(ids);
            return Task.FromResult<ConnectionId?>(Gone ? ids.First() : null);
        }
    }
}
