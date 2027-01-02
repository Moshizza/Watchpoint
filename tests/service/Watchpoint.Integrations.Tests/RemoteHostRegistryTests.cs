using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Integrations.Tests;

/// <summary>Remote hosts in the registry (IHO §9, §14): deletion and revocation, backup hosts and failover placement.</summary>
[Trait("layer", "U")]
[Trait("spec", "IHO")]
public sealed class RemoteHostRegistryTests : IAsyncDisposable
{
    private static readonly UserId Admin = UserId.From(Guid.CreateVersion7());
    private readonly FakeTimeProvider _time = TestTime.CreateProvider();
    private readonly InMemoryHostRepository _hosts = new();
    private readonly InMemoryPairingRepository _pairing = new();
    private readonly FakeRemoteHosts _remote = new();
    private readonly RecordingAudit _audit = new();
    private readonly List<Connection> _connections = [];
    private readonly HostRegistry _registry;

    public RemoteHostRegistryTests() => _registry = NewRegistry();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync() => await _registry.DisposeAsync();

    [Fact]
    public async Task IHO_U_046_Delete_is_refused_while_in_use_then_revokes_the_certificates_and_ends_the_session()
    {
        await _registry.StartAsync(Ct);
        var host = await PairAsync("A1", "A0");
        var other = await PairAsync("B1");

        // A connection placed on it.
        _connections.Add(RemoteConnection(host));
        var refused = await _registry.DeleteAsync(HostId.From(host), Admin, Ct);
        refused.Error.Code.Value.ShouldBe(HostingErrors.HostInUse);
        _connections.Clear();

        // Another host's backup.
        (await _registry.UpdateAsync(HostId.From(other), new HostUpdate(null, null) { ChangesBackupHost = true, BackupHost = HostId.From(host) }, null, Admin, Ct))
            .IsSuccess.ShouldBeTrue();
        (await _registry.DeleteAsync(HostId.From(host), Admin, Ct)).Error.Code.Value.ShouldBe(HostingErrors.HostInUse);
        (await _registry.UpdateAsync(HostId.From(other), new HostUpdate(null, null) { ChangesBackupHost = true, BackupHost = null }, null, Admin, Ct))
            .Value.BackupHost.ShouldBeNull();
        _registry.IsRevoked("A1").ShouldBeFalse();

        (await _registry.DeleteAsync(HostId.From(host), Admin, Ct)).IsSuccess.ShouldBeTrue();

        // Both its current and previous certificates are revoked, it is gone, its session was ended, the deletion audited.
        _registry.IsRevoked("A1").ShouldBeTrue();
        _registry.IsRevoked("a0").ShouldBeTrue();
        _registry.Credential(host).ShouldBeNull();
        _registry.Get(HostId.From(host)).Error.Code.Value.ShouldBe(HostingErrors.HostNotFound);
        _remote.Disconnects.ShouldContain((host, "revoked"));
        (await _pairing.RevokedAsync(Ct)).ShouldBe(["A1", "A0"], ignoreOrder: true);
        _audit.Records.ShouldContain(r => r.Action.Value == "integrations.hostDeleted" && r.Objects.Single().Id == host);

        // A node that starts later knows the revocation too.
        await using var restarted = NewRegistry();
        await restarted.StartAsync(Ct);
        restarted.IsRevoked("A1").ShouldBeTrue();
        restarted.IsRevoked("B1").ShouldBeFalse();
    }

    [Fact]
    public async Task IHO_U_046_Isolated_hosts_are_not_deleted_and_disabling_a_remote_host_ends_its_session()
    {
        var isolated = Guid.CreateVersion7();
        await _hosts.EnsureAsync(new HostRow(isolated, HostRegistry.IsolatedKind, LocalizedName.Of("pkg"), true, Environment.MachineName, "pkg:a@1"), Ct);
        await _registry.StartAsync(Ct);
        (await _registry.DeleteAsync(HostId.From(isolated), Admin, Ct)).Error.Code.Value.ShouldBe(HostingErrors.HostNotFound);

        var host = await PairAsync("C1");
        _registry.Credential(host)!.Enabled.ShouldBeTrue();
        (await _registry.SetEnabledAsync(HostId.From(host), false, Admin, Ct)).IsSuccess.ShouldBeTrue();
        _registry.Credential(host)!.Enabled.ShouldBeFalse();
        _remote.Disconnects.ShouldContain((host, "disabled"));

        // A backup host must be another paired remote host.
        (await _registry.UpdateAsync(HostId.From(host), new HostUpdate(null, null) { ChangesBackupHost = true, BackupHost = HostId.From(host) }, null, Admin, Ct))
            .Error.Code.Value.ShouldBe(Kernel.Results.CommonErrors.ValidationFailed([]).Code.Value);
        (await _registry.UpdateAsync(HostId.From(host), new HostUpdate(null, null) { ChangesBackupHost = true, BackupHost = HostId.From(isolated) }, null, Admin, Ct))
            .IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task IHO_U_036_Renewal_keeps_the_previous_certificate_until_the_host_connects_with_the_new_one()
    {
        await _registry.StartAsync(Ct);
        var host = await PairAsync("OLD");

        await _registry.SetCertificateAsync(host, "NEW", _time.GetUtcNow().AddYears(1), renewal: true, Ct);
        _registry.Credential(host).ShouldBe(new RemoteHostCredential(host, true, "NEW", "OLD"));

        await _registry.SetCertificateAsync(host, "NEW", default, renewal: false, Ct);
        _registry.Credential(host).ShouldBe(new RemoteHostCredential(host, true, "NEW", null));
        (await _hosts.ListAsync(Ct)).Single(r => r.Id == host).CertPreviousThumbprint.ShouldBeNull();
    }

    [Fact]
    public async Task IHO_U_049_Restart_renewal_and_deletion_of_a_remote_host_are_audited()
    {
        // Pairing codes and pair requests (success and failure) are audited by RemoteHostPairing (RemotePairingTests).
        await _registry.StartAsync(Ct);
        var host = await PairAsync("OLD");

        (await _registry.RestartAsync(HostId.From(host), Admin, Ct)).IsSuccess.ShouldBeTrue();
        await _registry.SetCertificateAsync(host, "NEW", _time.GetUtcNow().AddYears(1), renewal: true, Ct);
        await _registry.SetCertificateAsync(host, "NEW", default, renewal: false, Ct);
        (await _registry.DeleteAsync(HostId.From(host), Admin, Ct)).IsSuccess.ShouldBeTrue();

        _audit.Records.Select(r => (r.Action.Value, r.Severity)).ShouldBe([
            ("integrations.hostRestarted", AuditSeverity.Normal),
            ("integrations.hostCertificateRenewed", AuditSeverity.Sensitive),
            ("integrations.hostDeleted", AuditSeverity.Sensitive)]);
        _audit.Records.ShouldAllBe(r => r.Outcome == AuditOutcome.Success && r.Objects.Single().Id == host);
        _audit.Records[0].Actor.ShouldBe(AuditActor.User(Admin.Value, Admin.Value.ToString("D")));
        _audit.Records[1].Actor.ShouldBe(AuditActor.System("remote-host:" + host.ToString("D")));
        _audit.Records[1].Details!.Value.GetProperty("thumbprint").GetString().ShouldBe("NEW");
        _audit.Records[2].Details!.Value.GetProperty("thumbprint").GetString().ShouldBe("NEW");
    }

    [Fact]
    public async Task IHO_U_039_Backup_host_after_the_failover_delay_and_no_automatic_move_back()
    {
        await _registry.StartAsync(Ct);
        var primary = await PairAsync("P1");
        var backup = await PairAsync("K1");
        (await _registry.UpdateAsync(HostId.From(primary), new HostUpdate(null, null) { ChangesBackupHost = true, BackupHost = HostId.From(backup) }, null, Admin, Ct))
            .IsSuccess.ShouldBeTrue();
        var options = new HostingOptions { FailoverDelay = TimeSpan.FromMinutes(2) };
        var placement = new RemoteConnectionHost(null!, _remote, _registry, options, _time, NullLogger.Instance);
        var connection = RemoteConnection(primary);

        _remote.Set(primary, HostState.Ready);
        _remote.Set(backup, HostState.Ready);
        placement.Placement(connection).ShouldBe(primary);

        // The primary drops: it stays the placement until it has been unavailable for the delay.
        _remote.Set(primary, HostState.Unavailable, since: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromSeconds(119));
        placement.Placement(connection).ShouldBe(primary);
        _time.Advance(TimeSpan.FromSeconds(1));
        placement.Placement(connection).ShouldBe(backup);

        // The primary comes back: the connection stays on the backup until it is restarted by hand.
        _remote.Set(primary, HostState.Ready);
        placement.Placement(connection).ShouldBe(backup);
        placement.Forget(connection.Id);
        placement.Placement(connection).ShouldBe(primary);

        // A backup that is not connected either is no better: the connection waits for its own host.
        _remote.Set(primary, HostState.Unavailable, since: _time.GetUtcNow() - TimeSpan.FromHours(1));
        _remote.Set(backup, HostState.Unavailable, since: _time.GetUtcNow() - TimeSpan.FromHours(1));
        placement.Placement(connection).ShouldBe(primary);

        // Placement checks: remote needs a paired remote host; other modes take none.
        placement.CheckPlacement(HostMode.Remote, HostId.From(primary)).ShouldBeNull();
        placement.CheckPlacement(HostMode.Remote, HostId.From(Guid.CreateVersion7())).ShouldNotBeNull();
        new ConnectionHostRouter([placement]).CheckPlacement(HostMode.Remote, null).ShouldNotBeNull();
        new ConnectionHostRouter([placement]).CheckPlacement(HostMode.Isolated, HostId.From(primary)).ShouldNotBeNull();
    }

    [Fact]
    public async Task IHO_U_039_A_host_the_node_has_not_seen_yet_keeps_its_connections_for_the_failover_delay()
    {
        await _registry.StartAsync(Ct);
        var primary = await PairAsync("P1");
        var backup = await PairAsync("K1");
        (await _registry.UpdateAsync(HostId.From(primary), new HostUpdate(null, null) { ChangesBackupHost = true, BackupHost = HostId.From(backup) }, null, Admin, Ct))
            .IsSuccess.ShouldBeTrue();
        var options = new HostingOptions { FailoverDelay = TimeSpan.FromMinutes(2) };
        var placement = new RemoteConnectionHost(null!, _remote, _registry, options, _time, NullLogger.Instance);
        var connection = RemoteConnection(primary);

        // The node has just started (or the host was just paired) and the backup connected first: nothing says the primary is down.
        _remote.Set(backup, HostState.Ready);
        placement.Placement(connection).ShouldBe(primary, "a host not seen yet is not a host unavailable for the delay");

        // Placing the connection on it creates it, unavailable from then on: the delay counts from there.
        _remote.Set(primary, HostState.Unavailable, since: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromSeconds(119));
        placement.Placement(connection).ShouldBe(primary);
        _time.Advance(TimeSpan.FromSeconds(1));
        placement.Placement(connection).ShouldBe(backup);
    }

    [Fact]
    public async Task IHO_U_039_The_failover_is_due_when_the_delay_ends_whatever_the_backup_and_the_retries_do_meanwhile()
    {
        await _registry.StartAsync(Ct);
        var primary = await PairAsync("P1");
        var backup = await PairAsync("K1");
        var other = await PairAsync("O1");
        var options = new HostingOptions { FailoverDelay = TimeSpan.FromMinutes(2) };
        var router = new ConnectionHostRouter([new RemoteConnectionHost(null!, _remote, _registry, options, _time, NullLogger.Instance)]);
        var placement = new RemoteConnectionHost(null!, _remote, _registry, options, _time, NullLogger.Instance);
        var connection = RemoteConnection(primary);
        var down = _time.GetUtcNow();
        _remote.Set(primary, HostState.Unavailable, since: down);
        _remote.Set(backup, HostState.Ready);
        router.FailoverDue(connection).ShouldBeNull("no backup host");

        // The backup may be given after the connection started; it is told as a host change.
        var changes = 0;
        void Count(HostInfo host) => changes++;
        router.HostChanged += Count;
        (await _registry.UpdateAsync(HostId.From(primary), new HostUpdate(null, null) { ChangesBackupHost = true, BackupHost = HostId.From(backup) }, null, Admin, Ct))
            .IsSuccess.ShouldBeTrue();
        router.HostChanged -= Count;
        changes.ShouldBe(1);
        router.FailoverDue(connection).ShouldBe(TimeSpan.FromMinutes(2));

        // Retries, a republished connection and a backup that reconnects do not start the delay again.
        _time.Advance(TimeSpan.FromSeconds(50));
        placement.Placement(connection).ShouldBe(primary);
        placement.FailoverDue(connection with { Name = LocalizedName.Of("republished") }).ShouldBe(TimeSpan.FromSeconds(70));
        _remote.Set(backup, HostState.Unavailable, since: _time.GetUtcNow());
        placement.FailoverDue(connection).ShouldBeNull("no connected backup");
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Set(backup, HostState.Ready);
        placement.FailoverDue(connection).ShouldBe(TimeSpan.FromSeconds(60));

        // The primary was really back: the delay counts from its next loss.
        _remote.Set(primary, HostState.Ready);
        placement.FailoverDue(connection).ShouldBeNull();
        _time.Advance(TimeSpan.FromMinutes(5));
        _remote.Set(primary, HostState.Unavailable, since: _time.GetUtcNow());
        placement.FailoverDue(connection).ShouldBe(TimeSpan.FromMinutes(2));

        // Back at the very moment the delay ends: placed on it, once; moved, the primary being back changes nothing.
        _time.Advance(TimeSpan.FromMinutes(2));
        placement.FailoverDue(connection).ShouldBe(TimeSpan.Zero);
        _remote.Set(primary, HostState.Ready);
        placement.Placement(connection).ShouldBe(primary);
        _remote.Set(primary, HostState.Unavailable, since: _time.GetUtcNow() - TimeSpan.FromMinutes(2));
        placement.Placement(connection).ShouldBe(backup);
        placement.FailoverDue(connection).ShouldBeNull("already moved");
        _remote.Set(primary, HostState.Ready);
        placement.Placement(connection).ShouldBe(backup);

        // It waits for the host it is on: the backup, not its own host (IHO-U-051).
        router.ReadyHost(connection).ShouldBe(HostId.From(primary), "this one did not move it");
        placement.ReadyHost(connection).ShouldBe(HostId.From(backup));
        _remote.Set(backup, HostState.Unavailable, since: _time.GetUtcNow());
        placement.ReadyHost(connection).ShouldBeNull("the backup is away, whatever its own host does");
        _remote.Set(backup, HostState.Ready);

        // Given another host by hand, the connection goes there.
        placement.Placement(connection with { HostId = HostId.From(other) }).ShouldBe(other);
    }

    [Fact]
    public async Task IHO_U_061_A_remote_host_changed_on_another_node_is_followed()
    {
        var remote = new FakeRemoteHosts();
        await using var other = new HostRegistry(new HostRegistryFeed(), _hosts, _time, NullLogger<HostRegistry>.Instance, null, remote, _pairing, () => _connections, _audit,
            new TestWorkOwnership());
        await _registry.StartAsync(Ct);
        await other.StartAsync(Ct);
        var changed = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        other.Changed += info => changed.Enqueue(info.Id.Value);

        // Paired, its certificate renewed, renamed.
        var host = await PairAsync("D1");
        await FollowedAsync(() => other.Credential(host) is { Enabled: true, Thumbprint: "D1" });
        changed.ShouldBe([host]);
        await _registry.SetCertificateAsync(host, "D2", _time.GetUtcNow().AddYears(2), renewal: true, Ct);
        await FollowedAsync(() => other.Credential(host) is { Thumbprint: "D2", PreviousThumbprint: "D1" });
        (await _registry.UpdateAsync(HostId.From(host), new HostUpdate(LocalizedName.Of("Renamed"), null), null, Admin, Ct)).IsSuccess.ShouldBeTrue();
        await FollowedAsync(() => other.Get(HostId.From(host)).Value.Name.Default == "Renamed");
        remote.Disconnects.ShouldBeEmpty();

        // Disabled: its session on this node ends, its handshakes are refused.
        (await _registry.SetEnabledAsync(HostId.From(host), false, Admin, Ct)).IsSuccess.ShouldBeTrue();
        await FollowedAsync(() => other.Credential(host) is { Enabled: false });
        remote.Disconnects.ShouldBe([(host, "disabled")]);

        // Unpaired: gone, its certificates revoked.
        (await _registry.DeleteAsync(HostId.From(host), Admin, Ct)).IsSuccess.ShouldBeTrue();
        await FollowedAsync(() => other.Credential(host) is null);
        (other.IsRevoked("D1"), other.IsRevoked("D2")).ShouldBe((true, true));
        remote.Disconnects.ShouldBe([(host, "disabled"), (host, "revoked")]);

        // The container disposes it once per service it is registered as.
        await other.DisposeAsync();
        await other.DisposeAsync();

        async Task FollowedAsync(Func<bool> condition) => await Watchpoint.Testing.Async.Eventually.UntilAsync(() =>
        {
            _time.Advance(TimeSpan.FromMilliseconds(500));
            return condition();
        }, TimeSpan.FromSeconds(5), pollInterval: TimeSpan.FromMilliseconds(5), ct: Ct);
    }

    [Fact]
    public async Task IHO_U_062_A_change_of_a_remote_host_starts_from_the_current_row()
    {
        await using var other = new HostRegistry(new HostRegistryFeed(), _hosts, _time, NullLogger<HostRegistry>.Instance, null, new FakeRemoteHosts(), _pairing,
            () => _connections, _audit, new TestWorkOwnership());
        await _registry.StartAsync(Ct);
        await other.StartAsync(Ct);

        // Paired and used as a backup on the first node; the second one has not looked since.
        var host = await PairAsync("E1");
        var second = await PairAsync("F1");
        (await other.SetEnabledAsync(HostId.From(second), false, Admin, Ct)).IsSuccess.ShouldBeTrue();
        var third = await PairAsync("G1");
        (await _registry.UpdateAsync(HostId.From(third), new HostUpdate(null, null) { ChangesBackupHost = true, BackupHost = HostId.From(host) }, null, Admin, Ct))
            .IsSuccess.ShouldBeTrue();
        (await other.DeleteAsync(HostId.From(host), Admin, Ct)).Error.Code.Value.ShouldBe(HostingErrors.HostInUse);
    }

    /// <summary>A report writes the row it has read: a deletion in between must not be undone by it.</summary>
    [Theory]
    [InlineData("the report is being stored when the host is deleted")]
    [InlineData("the report comes after the deletion")]
    public async Task IHO_U_079_A_late_report_does_not_bring_a_deleted_host_back(string when)
    {
        var feed = new HostRegistryFeed();
        var slow = new SlowReports(_hosts);
        await using var registry = new HostRegistry(feed, slow, _time, NullLogger<HostRegistry>.Instance, null, _remote, _pairing, () => _connections, _audit);
        await registry.StartAsync(Ct);
        var host = await PairAsync("H1", registry: registry);
        _remote.Set(host, HostState.Ready, version: "1.0.0");

        Task<Result> deletion;
        if (when.StartsWith("the report is", StringComparison.Ordinal))
        {
            feed.OnHostEvent(host.ToString("D"), string.Empty, HostState.Ready, new HostTimelineEvent(_time.GetUtcNow(), "ready", "session open"));
            await slow.Reporting.Task.WaitAsync(Ct);
            deletion = registry.DeleteAsync(HostId.From(host), Admin, Ct);
            var waits = !deletion.IsCompleted;
            slow.Go.SetResult();
            waits.ShouldBeTrue("one after the other");
        }
        else
        {
            slow.Go.SetResult();
            deletion = registry.DeleteAsync(HostId.From(host), Admin, Ct);
            (await deletion).IsSuccess.ShouldBeTrue();
            feed.OnHostEvent(host.ToString("D"), string.Empty, HostState.Ready, new HostTimelineEvent(_time.GetUtcNow(), "ready", "session open"));
        }

        (await deletion).IsSuccess.ShouldBeTrue();
        feed.OnHostEvent(host.ToString("D"), string.Empty, HostState.Unavailable, new HostTimelineEvent(_time.GetUtcNow(), "disconnected", "session ended"));
        await registry.DisposeAsync(); // Everything reported is taken before.

        registry.All.ShouldBeEmpty();
        registry.Credential(host).ShouldBeNull();
        (await _hosts.EventsAsync(host, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, Ct)).ShouldBeEmpty("no timeline without its host");
    }

    private HostRegistry NewRegistry() =>
        new(new HostRegistryFeed(), _hosts, _time, NullLogger<HostRegistry>.Instance, null, _remote, _pairing, () => _connections, _audit);

    private async Task<Guid> PairAsync(string thumbprint, string? previous = null, HostRegistry? registry = null)
    {
        var id = Guid.CreateVersion7();
        var added = await (registry ?? _registry).AddRemoteAsync(new HostRow(id, HostRegistry.RemoteKind, LocalizedName.Of("host " + thumbprint), true, "machine-" + thumbprint, null)
        {
            CertThumbprint = thumbprint,
            CertPreviousThumbprint = previous,
            CertNotAfter = _time.GetUtcNow().AddYears(1),
        }, Ct);
        added.IsSuccess.ShouldBeTrue();
        return id;
    }

    private static Connection RemoteConnection(Guid host) =>
        ConnectionRuntimeTests.TestConnection(ConnectionId.New(), LocationId.From(Guid.CreateVersion7())) with { HostMode = HostMode.Remote, HostId = HostId.From(host) };

    internal sealed class FakeRemoteHosts : IRemoteHosts
    {
        private readonly Dictionary<Guid, RemoteHostSnapshot> _snapshots = [];

        public List<(Guid Host, string Reason)> Disconnects { get; } = [];

        public IReadOnlyList<RemoteHostSnapshot> Hosts => [.. _snapshots.Values];

        public void Set(Guid host, HostState state, DateTimeOffset? since = null, string? version = null) =>
            _snapshots[host] = new RemoteHostSnapshot(host, state, []) { Version = version, UnavailableSince = state == HostState.Ready ? null : since };

        public IConnector CreateConnector(Guid hostId, IsolatedConnectorSpec spec) => throw new NotSupportedException();

        public RemoteHostSnapshot? Find(Guid hostId) => _snapshots.GetValueOrDefault(hostId);

        public void Disconnect(Guid hostId, string reason) => Disconnects.Add((hostId, reason));
    }

    /// <summary>The store of the hosts, which keeps a report until the test lets it go.</summary>
    private sealed class SlowReports(InMemoryHostRepository inner) : IHostRepository
    {
        public TaskCompletionSource Reporting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ReportAsync(Guid id, string? version, string? os, string? arch, DateTimeOffset? lastSeen, CancellationToken ct)
        {
            Reporting.TrySetResult();
            await Go.Task.WaitAsync(ct);
            await inner.ReportAsync(id, version, os, arch, lastSeen, ct);
        }

        public Task<IReadOnlyList<HostRow>> ListAsync(CancellationToken ct) => inner.ListAsync(ct);

        public Task<HostRow> EnsureAsync(HostRow row, CancellationToken ct) => inner.EnsureAsync(row, ct);

        public Task<HostRow?> UpdateAsync(Guid id, LocalizedName name, bool enabled, Guid? backupHost, long expectedVersion, CancellationToken ct) =>
            inner.UpdateAsync(id, name, enabled, backupHost, expectedVersion, ct);

        public Task<bool> AddAsync(HostRow row, CancellationToken ct) => inner.AddAsync(row, ct);

        public Task SetCertificateAsync(Guid id, string? thumbprint, DateTimeOffset? notAfter, string? previousThumbprint, CancellationToken ct) =>
            inner.SetCertificateAsync(id, thumbprint, notAfter, previousThumbprint, ct);

        public Task<bool> DeleteAsync(Guid id, CancellationToken ct) => inner.DeleteAsync(id, ct);

        public Task AppendEventsAsync(IReadOnlyList<HostEventRow> events, CancellationToken ct) => inner.AppendEventsAsync(events, ct);

        public Task<IReadOnlyList<HostEventRow>> EventsAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) => inner.EventsAsync(id, from, to, ct);

        public Task<int> PurgeEventsAsync(DateTimeOffset before, CancellationToken ct) => inner.PurgeEventsAsync(before, ct);
    }

    private sealed class RecordingAudit : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            lock (Records)
            {
                Records.Add(record);
            }

            return ValueTask.CompletedTask;
        }
    }
}
