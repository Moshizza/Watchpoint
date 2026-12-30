using System.Runtime.CompilerServices;
using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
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

    private sealed class Naming(string type, string module, string permission, Guid[]? hard = null, Guid[]? soft = null) : IConfigurableObjectType
    {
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
            yield return new ConfigDocument(new ConfigObjectRef(type, Guid.NewGuid()), 1, Doc($$"""{"name":{"default":"{{type}}"}}"""));
        }

        public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<Problem>>([]);

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => Refs(hard);

        public IReadOnlyList<ConfigObjectRef> GetSoftReferences(JsonElement content) => Refs(soft);

        private static List<ConfigObjectRef> Refs(Guid[]? ids) => [.. (ids ?? []).Select(i => new ConfigObjectRef(i == _server.Value ? "registry.server" : "registry.device", i))];
    }
}
