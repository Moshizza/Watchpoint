using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Live;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

public sealed class HostRegistryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IHO_U_028_Host_registry_tracks_host_state_settings_and_timeline_and_feeds_the_hosts_topic()
    {
        var directory = new FakeHostDirectory();
        var hostA = HostIds.Isolated(Environment.MachineName, "package:acme.a");
        var hostB = HostIds.Isolated(Environment.MachineName, "package:acme.b");
        var connection = Guid.CreateVersion7();
        directory.Put(new IsolatedHostSnapshot(hostA, "package:acme.a", HostState.Ready, true, [connection], HostResourceLimits.Default, "job-object")
        {
            Version = "1.4.0",
            Os = "linux",
            Arch = "x64",
            Status = new IsolatedHostStatus(3.5, 50_000_000, 20_000_000, 12, 0),
        });
        directory.Put(new IsolatedHostSnapshot(hostB, "package:acme.b", HostState.Stopped, true, [], HostResourceLimits.Default, "none"));
        var repository = new InMemoryHostRepository();
        var feed = new HostRegistryFeed();
        var registry = new HostRegistry(feed, repository, TestTime.CreateProvider(), NullLogger<HostRegistry>.Instance, directory);
        await registry.StartAsync(Ct);
        var changes = new List<HostInfo>();
        registry.Changed += h =>
        {
            lock (changes)
            {
                changes.Add(h);
            }
        };

        // Hosts of the directory are listed with their state, resources and connections; a host is named after its group key.
        registry.All.Select(h => h.Id.Value).ShouldBe([hostA, hostB]);
        var a = registry.Get(HostId.From(hostA)).Value;
        (a.Kind, a.State, a.Name.Default, a.Enabled, a.Version, a.Machine).ShouldBe((HostKind.Isolated, HostState.Ready, "package:acme.a", true, "1.4.0", Environment.MachineName));
        a.Connections.ShouldBe([ConnectionId.From(connection)]);
        a.Resources.ShouldBe(new HostResourceStatus(3.5, 50_000_000, 20_000_000, 12, 0, 1024, "job-object"));
        registry.Get(HostId.New()).Error.Code.Value.ShouldBe(HostingErrors.HostNotFound);

        // The live topic sends a snapshot, then one delta per change of a host it follows.
        var topic = new HostsTopic(registry);
        topic.Permission.ShouldBe(PermissionCode.FromTrusted("config.integrations.view"));
        var sink = new Sink();
        var subscription = (await topic.CreateAsync(new User(), JsonDocument.Parse($$"""{"ids":["{{hostA}}"]}""").RootElement, null, sink, Ct)).Value;
        await subscription.StartAsync(Ct);
        sink.Snapshot.Cast<HostStatusItem>().Select(i => (i.Id, i.State, i.Connections, i.CpuPercent)).ShouldBe([(hostA, "ready", 1, (double?)3.5)]);
        (await topic.CreateAsync(new User(), JsonDocument.Parse("""{"ids":["x"]}""").RootElement, null, new Sink(), Ct)).IsSuccess.ShouldBeFalse();

        // What a host reports is stored: the row on first report, the timeline entries as they come.
        feed.OnHostEvent(hostA.ToString("D"), "package:acme.a", HostState.Faulted, new HostTimelineEvent(TestTime.Start, "exited", "exit code 3")
        {
            ExitCode = 3,
            StderrTail = ["boom"],
        });
        feed.OnHostEvent(hostA.ToString("D"), "package:acme.a", HostState.Ready, new HostTimelineEvent(TestTime.Start.AddSeconds(2), "ready", "pid 42"));
        await Eventually.UntilAsync(() => sink.Deltas.Count >= 2, ct: Ct);
        (await repository.ListAsync(Ct)).Single().Id.ShouldBe(hostA);
        var timeline = (await registry.TimelineAsync(HostId.From(hostA), TestTime.Start.AddMinutes(-1), TestTime.Start.AddMinutes(1), Ct)).Value;
        timeline.Select(e => (e.Kind, e.Detail)).ShouldBe([("exited", "exit code 3"), ("ready", "pid 42")]);
        (timeline[0].ExitCode, timeline[0].StderrTail.Single()).ShouldBe((3, "boom"));
        sink.Deltas.ShouldAllBe(d => d.Key == hostA.ToString("N"));

        // Renaming needs the current version; a stale one is a conflict.
        var version = registry.Get(HostId.From(hostA)).Value.RowVersion;
        var renamed = await registry.UpdateAsync(HostId.From(hostA), new HostUpdate(LocalizedName.Of("Acme A"), null), version, UserId.New(), Ct);
        renamed.Value.Name.Default.ShouldBe("Acme A");
        (await registry.UpdateAsync(HostId.From(hostA), new HostUpdate(LocalizedName.Of("Again"), null), version, UserId.New(), Ct))
            .Error.Code.Value.ShouldBe("common.version.conflict");

        // Restart goes to the directory; a disabled host is stopped and cannot be restarted until it is enabled again.
        (await registry.RestartAsync(HostId.From(hostA), UserId.New(), Ct)).IsSuccess.ShouldBeTrue();
        directory.Restarts.ShouldBe([hostA]);
        (await registry.SetEnabledAsync(HostId.From(hostA), false, UserId.New(), Ct)).IsSuccess.ShouldBeTrue();
        directory.Enabled[hostA].ShouldBeFalse();
        registry.Get(HostId.From(hostA)).Value.Enabled.ShouldBeFalse();
        (await registry.RestartAsync(HostId.From(hostA), UserId.New(), Ct)).Error.Code.Value.ShouldBe(HostingErrors.HostDisabled);
        directory.Restarts.Count.ShouldBe(1);
        lock (changes)
        {
            changes.Last().Enabled.ShouldBeFalse();
        }

        await subscription.DisposeAsync();
        await registry.DisposeAsync();

        // A disabled host stays down when the node starts again: the stored setting goes to the directory first.
        var restartedDirectory = new FakeHostDirectory();
        var next = new HostRegistry(new HostRegistryFeed(), repository, TestTime.CreateProvider(), NullLogger<HostRegistry>.Instance, restartedDirectory);
        await next.StartAsync(Ct);
        restartedDirectory.Enabled[hostA].ShouldBeFalse();
        var stored = next.Get(HostId.From(hostA)).Value;
        (stored.Name.Default, stored.Enabled, stored.State).ShouldBe(("Acme A", false, HostState.Stopped));
        await next.DisposeAsync();
    }

    private sealed class Sink : ILiveSink
    {
        private readonly List<(long Sequence, object Item, string? Key)> _deltas = [];

        public string SubscriptionId => "s";

        public List<object> Snapshot { get; } = [];

        public IReadOnlyList<(long Sequence, object Item, string? Key)> Deltas
        {
            get
            {
                lock (_deltas)
                {
                    return [.. _deltas];
                }
            }
        }

        void ILiveSink.Snapshot(long sequence, IReadOnlyList<object> items, bool last) => Snapshot.AddRange(items);

        public void Delta(long sequence, object item, string? coalesceKey)
        {
            lock (_deltas)
            {
                _deltas.Add((sequence, item, coalesceKey));
            }
        }

        public void Resync(string reason)
        {
        }
    }

    private sealed class User : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => default;

        public SessionId SessionId => default;

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => true;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);
    }
}
