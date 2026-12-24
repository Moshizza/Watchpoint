using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Live;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Live;

namespace Watchpoint.Integrations.Tests;

/// <summary>The <c>connections</c> and <c>hosts</c> topics lose no update (spec API §8.4; T1.25e).</summary>
[Trait("layer", "U")]
[Trait("spec", "API")]
public sealed class LiveOrderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonElement Everything => JsonDocument.Parse("{}").RootElement;

    [Fact]
    public async Task API_U_069_Connections_changing_together_all_reach_the_client()
    {
        var feed = new Feed(ConnectionId.New(), ConnectionId.New());
        var client = new LiveClientModel(i => ((ConnectionStatusItem)i).Id.ToString());
        await using var subscription = await StartAsync(new ConnectionsTopic(feed), client);

        using var held = client.HoldNextDelta();
        var first = Task.Run(() => feed.Change(0, ConnectionState.Faulted), Ct);
        await held.ReachedAsync();
        feed.Change(1, ConnectionState.Faulted);
        held.Release();
        await first;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 2, ct: Ct);
        client.Overtaken.ShouldBe(0);
        client.View.Values.Cast<ConnectionStatusItem>().ShouldAllBe(i => i.State == "faulted");
    }

    [Fact]
    public async Task API_U_065_A_connection_changing_during_the_snapshot_is_shown_as_it_is_now()
    {
        var feed = new Feed(ConnectionId.New());
        var client = new LiveClientModel(i => ((ConnectionStatusItem)i).Id.ToString());

        using var held = client.HoldNextSnapshot();
        var starting = Task.Run(() => StartAsync(new ConnectionsTopic(feed), client), Ct);
        await held.ReachedAsync();
        feed.Change(0, ConnectionState.Faulted);
        held.Release();
        await using var subscription = await starting;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 1, ct: Ct);
        client.View.Values.Cast<ConnectionStatusItem>().Single().State.ShouldBe("faulted");
    }

    [Fact]
    public async Task API_U_069_Hosts_changing_together_all_reach_the_client()
    {
        await using var hosts = await Hosts.StartAsync();
        var client = new LiveClientModel(i => ((HostStatusItem)i).Id.ToString());
        await using var subscription = await StartAsync(new HostsTopic(hosts.Registry), client);

        using var held = client.HoldNextDelta();
        hosts.Put(hosts.A, HostState.Faulted);
        hosts.Feed.OnHostStatus(hosts.A.ToString("D"));
        await held.ReachedAsync();
        (await hosts.Registry.SetEnabledAsync(HostId.From(hosts.B), false, UserId.New(), Ct)).IsSuccess.ShouldBeTrue();
        held.Release();

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 2, ct: Ct);
        client.Overtaken.ShouldBe(0);
        client.Shown<HostStatusItem>(hosts.A.ToString())!.State.ShouldBe("faulted");
        client.Shown<HostStatusItem>(hosts.B.ToString())!.Enabled.ShouldBeFalse();
    }

    [Fact]
    public async Task API_U_065_A_host_changing_during_the_snapshot_is_shown_as_it_is_now()
    {
        await using var hosts = await Hosts.StartAsync();
        var client = new LiveClientModel(i => ((HostStatusItem)i).Id.ToString());

        using var held = client.HoldNextSnapshot();
        var starting = Task.Run(() => StartAsync(new HostsTopic(hosts.Registry), client), Ct);
        await held.ReachedAsync();
        (await hosts.Registry.SetEnabledAsync(HostId.From(hosts.B), false, UserId.New(), Ct)).IsSuccess.ShouldBeTrue();
        held.Release();
        await using var subscription = await starting;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 1, ct: Ct);
        client.Shown<HostStatusItem>(hosts.B.ToString())!.Enabled.ShouldBeFalse();
    }

    private static async Task<ILiveSubscription> StartAsync(ILiveTopic topic, LiveClientModel client)
    {
        var subscription = (await topic.CreateAsync(null!, Everything, null, client, Ct)).Value;
        await subscription.StartAsync(Ct);
        return subscription;
    }

    private sealed class Feed(params ConnectionId[] ids) : IConnectionStatusFeed
    {
        private readonly ConnectionStatus[] _statuses = [.. ids.Select(id => new ConnectionStatus(id, ConnectionState.Connected, null, DateTimeOffset.UnixEpoch, 0, null, ConnectionCounters.Zero))];

        public event EventHandler<ConnectionStatusChangedEventArgs>? StatusChanged;

        public IReadOnlyList<ConnectionStatus> Statuses() => [.. _statuses];

        public void Change(int index, ConnectionState state)
        {
            var status = _statuses[index] = _statuses[index] with { State = state };
            StatusChanged?.Invoke(this, new ConnectionStatusChangedEventArgs(ConnectionState.Connected, status));
        }
    }

    private sealed class Hosts(HostRegistry registry, HostRegistryFeed feed, FakeHostDirectory directory, Guid a, Guid b) : IAsyncDisposable
    {
        public HostRegistry Registry => registry;

        public HostRegistryFeed Feed => feed;

        public Guid A => a;

        public Guid B => b;

        public static async Task<Hosts> StartAsync()
        {
            var a = HostIds.Isolated(Environment.MachineName, "package:acme.a");
            var b = HostIds.Isolated(Environment.MachineName, "package:acme.b");
            var directory = new FakeHostDirectory();
            directory.Put(Snapshot(a, "package:acme.a", HostState.Ready));
            directory.Put(Snapshot(b, "package:acme.b", HostState.Ready));
            var repository = new InMemoryHostRepository();
            await repository.EnsureAsync(new HostRow(b, HostRegistry.IsolatedKind, LocalizedName.Of("b"), true, Environment.MachineName, "package:acme.b"), Ct);
            var feed = new HostRegistryFeed();
            var registry = new HostRegistry(feed, repository, TimeProvider.System, NullLogger<HostRegistry>.Instance, directory);
            await registry.StartAsync(Ct);
            return new Hosts(registry, feed, directory, a, b);
        }

        public void Put(Guid id, HostState state) => directory.Put(Snapshot(id, "package:acme.a", state));

        public ValueTask DisposeAsync() => registry.DisposeAsync();

        private static IsolatedHostSnapshot Snapshot(Guid id, string group, HostState state) =>
            new(id, group, state, true, [], HostResourceLimits.Default, "none");
    }
}
