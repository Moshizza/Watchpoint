using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Host;
using Watchpoint.Scripting.Tests.Gateway;
using Watchpoint.Scripting.Tests.NodeSide;
using Xunit;

namespace Watchpoint.Scripting.Tests.Objects;

/// <summary>The devices of scripts while these run, stop, move to another node and go (SCR §8 <i>Virtual devices</i>).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCR")]
public sealed class DeviceCareTests : IDisposable
{
    private const string Code = "export function next() { return 1; }";

    private readonly SiteHarness _site = new();
    private readonly FakeScripts _store = new();
    private readonly FakeIngest _ingest = new();

    public void Dispose() => _site.Dispose();

    [Fact]
    public async Task SCR_U_169_The_devices_of_a_script_are_offline_while_it_does_not_run()
    {
        var (doors, lights) = (Guid.NewGuid(), Guid.NewGuid());
        _store.Put(doors, "doors", 1, Code);
        _store.Put(lights, "lights", 1, "throw new Error('no');");
        await DefineAsync(doors);
        await DefineAsync(lights);
        await using var node = new Node(this);
        await node.LaterAsync(() => Last(doors) == Connectivity.Online && Last(lights) == Connectivity.Offline);

        _store.Put(doors, "doors", 2, Code, enabled: false);
        _store.Put(lights, "lights", 2, Code);
        node.Runner.Changed();
        await node.LaterAsync(() => Last(doors) == Connectivity.Offline && Last(lights) == Connectivity.Online);

        // A version that does not load leaves the one before it running.
        _store.Put(lights, "lights", 3, "throw new Error('no');");
        node.Runner.Changed();
        await NodeHarness.UntilAsync(() => node.Harness.Events.Any(e => e.Contains($"{lights} 3", StringComparison.Ordinal)));
        var said = Count(lights);
        await node.LaterAsync(() => Count(lights) > said + 1);
        Last(lights).ShouldBe(Connectivity.Online);
    }

    [Fact]
    public async Task SCR_U_170_Another_node_goes_on_and_the_devices_never_go_offline()
    {
        var doors = Guid.NewGuid();
        _store.Put(doors, "doors", 1, Code);
        await DefineAsync(doors);
        await using var first = new Node(this);
        await first.LaterAsync(() => Last(doors) == Connectivity.Online);

        // The first one dies with its lease; nobody runs the script for longer than the patience of a node.
        first.Gate.Lose(ScriptRunner.Lease);
        await NodeHarness.UntilAsync(() => first.Harness.Manager.GetState(doors) is null);
        var said = Count(doors);
        for (var i = 0; i < 20; i++)
        {
            first.Harness.Time.Advance(DeviceCare.Every);
            await Task.Yield();
        }

        Count(doors).ShouldBe(said, "a node that does not run the scripts says nothing");
        await using var second = new Node(this);
        await second.LaterAsync(() => Count(doors) > said + 1);
        _ingest.Said.ShouldAllBe(o => o.Health!.Connectivity == Connectivity.Online);
    }

    [Fact]
    public async Task SCR_U_171_A_new_start_of_the_script_host_is_waited_for_and_a_longer_one_is_not()
    {
        var doors = Guid.NewGuid();
        _store.Put(doors, "doors", 1, Code);
        await DefineAsync(doors);
        await using var node = new Node(this);
        await node.LaterAsync(() => Last(doors) == Connectivity.Online);
        var launches = node.Harness.Host.Launches;
        node.Harness.Host.Current.Kill();
        await node.LaterAsync(() => node.Harness.Host.Launches > launches && node.Harness.Manager.GetState(doors) is { Deployed: true });
        var said = Count(doors);
        await node.LaterAsync(() => Count(doors) > said);
        _ingest.Said.ShouldAllBe(o => o.Health!.Connectivity == Connectivity.Online);

        node.Harness.Host.Passive = true;
        node.Harness.Host.Current.Kill();
        await NodeHarness.UntilAsync(() => node.Harness.Manager.GetState(doors) is not { Deployed: true });
        var since = node.Harness.Time.GetUtcNow();
        await node.LaterAsync(() => Last(doors) == Connectivity.Offline);
        (node.Harness.Time.GetUtcNow() - since).ShouldBeGreaterThanOrEqualTo(DeviceCare.Patience);
        node.Harness.Host.Passive = false;
        await node.LaterAsync(() => Last(doors) == Connectivity.Online);
    }

    [Fact]
    public async Task SCR_U_172_The_devices_go_with_their_script()
    {
        var (doors, lights) = (Guid.NewGuid(), Guid.NewGuid());
        _store.Put(doors, "doors", 1, Code);
        _store.Put(lights, "lights", 1, Code);
        await DefineAsync(doors);
        await DefineAsync(lights);
        await using var node = new Node(this);
        await node.LaterAsync(() => Last(doors) == Connectivity.Online);

        // Without the database nobody knows whether the script is gone.
        _store.Fault = new TimeoutException("away");
        var reads = _store.Reads;
        await node.LaterAsync(() => _store.Reads > reads + 1);
        Servers(doors).ShouldBe(1);
        _store.Remove(doors);
        _store.Fault = null;
        await node.LaterAsync(() => Servers(doors) == 0);

        var written = _site.Registry.Written[^1];
        written.Context.Origin.ShouldBe(ScriptServers.OriginOf(ConnectionId.From(doors)));
        written.Batch.Changes.ShouldHaveSingleItem().ShouldBeOfType<RegistryChange.DeleteServer>().DeleteDevices.ShouldBeTrue();
        Servers(lights).ShouldBe(1);
    }

    private int Servers(Guid script) => _site.Registry.GetServersOfConnection(ConnectionId.From(script)).Count;

    private int Count(Guid script)
    {
        lock (_ingest.Said)
        {
            return _ingest.Said.Count(o => o.Connection.Value == script);
        }
    }

    private Connectivity? Last(Guid script)
    {
        lock (_ingest.Said)
        {
            return _ingest.Said.LastOrDefault(o => o.Connection.Value == script)?.Health!.Connectivity;
        }
    }

    private async Task DefineAsync(Guid script)
    {
        var server = new ScriptDevices(_site.Registry).NewServer(script, "script");
        var device = ScriptDevices.NewDevice(script, server.Id, "count", "Count", new TypeRef(TypeId.FromTrusted("generic.analog-input"), new SemVersion(1, 0, 0)), _site.FloorA);
        (await _site.Registry.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertServer(server, 0), new RegistryChange.UpsertDevice(device, 0)]),
            new Registry.Contracts.ChangeContext(null, ScriptServers.OriginOf(server.ConnectionId)), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
    }

    /// <summary>A node that runs the scripts of the site.</summary>
    private sealed class Node : IAsyncDisposable
    {
        public Node(DeviceCareTests site)
        {
            Harness = new NodeHarness();
            var care = new DeviceCare(site._site.Registry, site._site.Registry, site._ingest, site._store, Harness.Manager, Harness.Time, NullLoggerFactory.Instance);
            Runner = new ScriptRunner(site._store, Harness.Manager, Gate, [Harness], Harness.Time, NullLoggerFactory.Instance, care);
            _ = Runner.StartAsync(TestContext.Current.CancellationToken);
            Runner.Begin();
            Gate.Gain(ScriptRunner.Lease);
        }

        public TestLeaseGate Gate { get; } = new();

        public NodeHarness Harness { get; }

        public ScriptRunner Runner { get; }

        /// <summary>Lets the time go on until something holds.</summary>
        public Task LaterAsync(Func<bool> condition) => NodeHarness.UntilAsync(() =>
        {
            Harness.Time.Advance(TimeSpan.FromSeconds(1));
            return condition();
        });

        public async ValueTask DisposeAsync()
        {
            await Runner.StopAsync(CancellationToken.None);
            Runner.Dispose();
            await Harness.DisposeAsync();
        }
    }
}
