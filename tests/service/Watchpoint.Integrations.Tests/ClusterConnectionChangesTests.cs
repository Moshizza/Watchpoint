using Watchpoint.Model.Documents;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

/// <summary>Two nodes on one database: a connection changed on one is followed by the other (spec IRT §7.6, issue #460).</summary>
[Trait("layer", "U")]
[Trait("spec", "IRT")]
public sealed class ClusterConnectionChangesTests : IAsyncLifetime
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);
    private readonly Outage _outage;
    private readonly TestWorkOwnership _ownsA = new();
    private readonly TestWorkOwnership _ownsB = new();
    private readonly ConnectionHarness _a;
    private readonly ConnectionHarness _b;

    public ClusterConnectionChangesTests()
    {
        var stored = new InMemoryConnectionRepository();
        var vault = new FakeVault();
        _outage = new Outage(stored);
        _a = new ConnectionHarness { Ownership = _ownsA, Repository = stored, Vault = vault };
        _b = new ConnectionHarness { Ownership = _ownsB, Repository = stored, Vault = vault, Database = _outage };
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _a.Manager.ActivateAsync(Ct);
        await _b.Manager.ActivateAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _outage.Down = false;
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Fact]
    public async Task IRT_U_085_A_connection_created_on_another_node_is_declared_and_runs_after_a_takeover()
    {
        var first = await _a.CreateAsync("First");
        await FollowedAsync(() => _ownsB.Declared.Contains(first), "B declares the connection created on A");
        _b.Manager.Get(first).IsSuccess.ShouldBeTrue();

        // Created and taken over before B looked again: the row is read first.
        var second = await _a.CreateAsync("Second");
        _ownsB.Gain(second, 5);
        await _b.WaitForAsync(second, ConnectionState.Connected);
    }

    [Fact]
    public async Task IRT_U_141_A_connection_says_why_it_waits_for_its_package_and_starts_by_itself()
    {
        var id = await KnownToBothAsync();
        _b.Packages.State = PackageState.Invalid;
        _b.Packages.Absence = new PackageAbsence(PackageAbsence.Fetching);
        _b.Packages.RaiseChanged(PackageState.Active);

        _ownsB.Gain(id, 1);
        await FollowedAsync(() => _b.Manager.GetStatus(id).Reason?.Key == "irt.connection.packageFetching", "B waits for the package");
        _b.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Configured);
        _b.Host.Created.ShouldBeEmpty();

        // The reason follows what the node learns, also without an event of the catalogue.
        _b.Packages.Absence = new PackageAbsence(PackageAbsence.Refused, "irt.package.untrusted_key");
        await FollowedAsync(() => _b.Manager.GetStatus(id).Reason?.Key == "irt.connection.packageRefused", "the reason changes");

        // It is there: no event is needed either (it may have come between the two reads).
        _b.Packages.State = PackageState.Active;
        _b.Packages.Absence = null;
        await FollowedAsync(() => _b.Manager.GetStatus(id).State == ConnectionState.Connected, "it starts by itself");
    }

    [Fact]
    public async Task IRT_U_142_An_upgrade_waits_for_the_target_version_to_reach_the_node_that_runs_it()
    {
        var id = await KnownToBothAsync();
        _ownsA.Gain(id, 1);
        await _a.WaitForAsync(id, ConnectionState.Connected);
        SemVersion next = new(1, 5, 0);
        _a.Packages.Others[next] = new OtherVersion(State: PackageState.Invalid, Absence: new PackageAbsence(PackageAbsence.Fetching));
        _b.Packages.Others[next] = new OtherVersion();

        (await _b.Manager.StartUpgradeAsync(id, next, new Dictionary<string, string>(), ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();
        for (var i = 0; i < 5; i++)
        {
            await _a.AdvanceUntilAsync(() => _a.Manager.GetStatus(id).Upgrading, Step, "A knows of the upgrade");
            _a.Clock.Advance(Step);
        }

        _a.Repository.Latest(id)!.Phase.ShouldBe(UpgradePhase.Requested, "not refused while the version is on its way");

        _a.Packages.Others[next] = new OtherVersion();
        await _a.AdvanceUntilAsync(() => _a.Repository.Latest(id) is { Phase: UpgradePhase.Upgraded }, Step, "A upgrades once it has the version");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task IRT_U_198_An_upgrade_goes_on_whose_target_arrives_between_two_questions_about_it(int questions)
    {
        var id = await KnownToBothAsync();
        _ownsA.Gain(id, 1);
        await _a.WaitForAsync(id, ConnectionState.Connected);
        SemVersion next = new(1, 5, 0);
        _a.Packages.Others[next] = new OtherVersion(State: PackageState.Invalid, Absence: new PackageAbsence(PackageAbsence.Fetching));
        _b.Packages.Others[next] = new OtherVersion();
        var asked = 0;
        _a.Packages.Answered = version =>
        {
            if (version == next && Interlocked.Increment(ref asked) == questions)
            {
                _a.Packages.Others[next] = new OtherVersion();
            }
        };

        (await _b.Manager.StartUpgradeAsync(id, next, new Dictionary<string, string>(), ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();

        await _a.AdvanceUntilAsync(() => _a.Repository.Latest(id) is { Phase: UpgradePhase.Upgraded or UpgradePhase.Refused }, Step, "the upgrade ends");
        _a.Repository.Latest(id)!.Phase.ShouldBe(UpgradePhase.Upgraded);
    }

    [Fact]
    public async Task IRT_U_199_A_connection_whose_package_arrives_between_two_questions_about_it_does_not_wait_any_more()
    {
        var id = await KnownToBothAsync();
        _b.Packages.State = PackageState.Invalid;
        _b.Packages.Absence = new PackageAbsence(PackageAbsence.Fetching);
        _b.Packages.RaiseChanged(PackageState.Active);
        _ownsB.Gain(id, 1);
        await FollowedAsync(() => _b.Manager.GetStatus(id).Reason?.Key == "irt.connection.packageFetching", "B waits for the package");

        List<string?> reasons = [];
        _b.Packages.Answered = _ =>
        {
            _b.Packages.State = PackageState.Active;
            _b.Packages.Absence = null;
        };
        await FollowedAsync(() =>
        {
            reasons.Add(_b.Manager.GetStatus(id).Reason?.Key);
            return _b.Manager.GetStatus(id).State == ConnectionState.Connected;
        }, "it starts by itself");

        reasons.ShouldNotContain("irt.connection.packageUnavailable", "it was there by then");
    }

    [Fact]
    public async Task IRT_U_145_An_upgrade_whose_target_never_arrives_is_refused_after_10_minutes()
    {
        var id = await KnownToBothAsync();
        _ownsA.Gain(id, 1);
        await _a.WaitForAsync(id, ConnectionState.Connected);
        SemVersion next = new(1, 5, 0);
        _a.Packages.Others[next] = new OtherVersion(State: PackageState.Invalid, Absence: new PackageAbsence(PackageAbsence.Fetching));
        _b.Packages.Others[next] = new OtherVersion();
        (await _b.Manager.StartUpgradeAsync(id, next, new Dictionary<string, string>(), ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();

        await _a.AdvanceUntilAsync(() => _a.Repository.Latest(id) is { Phase: UpgradePhase.Refused }, TimeSpan.FromSeconds(30), "it is given up");

        var run = _a.Repository.Latest(id)!;
        (_a.Clock.GetUtcNow() - run.StartedAt).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMinutes(10));
        run.Reason!.Key.ShouldBe("irt.package.not_active");
        _a.Manager.Get(id).Value.PackageVersion.ShouldBe(ConnectionHarness.Version);
        _a.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Connected);
    }

    [Fact]
    public async Task IRT_U_102_An_upgrade_asked_on_another_node_is_carried_out_by_the_owner()
    {
        var id = await KnownToBothAsync();
        _ownsA.Gain(id, 1);
        await _a.WaitForAsync(id, ConnectionState.Connected);
        SemVersion next = new(1, 5, 0);
        _a.Packages.Others[next] = new OtherVersion();
        _b.Packages.Others[next] = new OtherVersion();

        var asked = await _b.Manager.StartUpgradeAsync(id, next, new Dictionary<string, string>(), ConnectionHarness.Ctx, Ct);
        asked.IsSuccess.ShouldBeTrue(asked.IsSuccess ? null : asked.Error.Code.Value);
        _b.Host.Created.ShouldBeEmpty("this node does not run the connection");

        // Each node has its own clock: A has to look at the table, then wait out the trial.
        await _a.AdvanceUntilAsync(() => _a.Repository.Latest(id) is { Phase: UpgradePhase.Upgraded }, Step, "A upgrades what it owns");
        _a.Host.Connections[^1].PackageVersion.ShouldBe(next);
        _b.Host.Created.ShouldBeEmpty();
        await FollowedAsync(() => !_b.Manager.GetStatus(id).Upgrading, "B learns it ended");
    }

    [Fact]
    public async Task IRT_U_086_A_node_takes_over_with_the_current_settings_and_restarts_when_they_change()
    {
        var id = await KnownToBothAsync();
        await UpdateOnAAsync(id, new ConnectionUpdate(Settings: ConnectionHarness.Json("""{ "host": "second.local", "port": 443 }""")));
        _ownsB.Gain(id, 5);
        await _b.WaitForAsync(id, ConnectionState.Connected);
        Host(id).ShouldBe("second.local");
        _b.Host.Created.Count.ShouldBe(1);

        // Another name needs no restart, other settings do.
        await UpdateOnAAsync(id, new ConnectionUpdate(Name: LocalizedName.Of("Renamed")));
        await FollowedAsync(() => _b.Manager.Get(id).Value.Name.Default == "Renamed", "B knows the new name");
        _b.Host.Created.Count.ShouldBe(1);
        await UpdateOnAAsync(id, new ConnectionUpdate(Settings: ConnectionHarness.Json("""{ "host": "third.local", "port": 443 }""")));
        await FollowedAsync(() => _b.Host.Created.Count == 2, "B runs it with the new settings");
        Host(id).ShouldBe("third.local");
    }

    [Fact]
    public async Task IRT_U_087_A_connection_disabled_or_deleted_on_another_node_stops_and_does_not_start_after_a_takeover()
    {
        var running = await KnownToBothAsync("Running");
        var idle = await KnownToBothAsync("Idle");
        var gone = await KnownToBothAsync("Gone");
        _ownsB.Gain(running, 5);
        await _b.WaitForAsync(running, ConnectionState.Connected);

        (await _a.Manager.StopAsync(running, Ct)).IsSuccess.ShouldBeTrue();
        await FollowedAsync(() => _b.Manager.GetStatus(running).State == ConnectionState.Disabled, "B stops the disabled connection");
        (await _a.Manager.StartAsync(running, Ct)).IsSuccess.ShouldBeTrue();
        await FollowedAsync(() => _b.Host.Created.Count == 2 && _b.Manager.GetStatus(running).State == ConnectionState.Connected, "B starts it again");
        (await _a.Manager.DeleteAsync(running, false, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();
        await FollowedAsync(() => !_b.Manager.Get(running).IsSuccess, "B forgets the deleted connection");

        // Taken over before B looked again.
        (await _a.Manager.StopAsync(idle, Ct)).IsSuccess.ShouldBeTrue();
        (await _a.Manager.DeleteAsync(gone, false, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();
        _ownsB.Gain(idle, 6);
        _ownsB.Gain(gone, 7);
        await Eventually.UntilAsync(() => !_b.Manager.Get(gone).IsSuccess && !_b.Manager.Get(idle).Value.Enabled, TestTimeouts.Default,
            "B read both rows", ct: Ct);
        await FollowedAsync(() => _ownsB.Declared.Count == 0, "B declares none of them");
        _b.Host.Created.Count.ShouldBe(2);
    }

    [Fact]
    public async Task IRT_U_088_A_node_that_only_follows_a_change_records_nothing()
    {
        var id = await KnownToBothAsync();
        (await _a.Manager.StopAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        await _a.RecordedAsync(id);
        var rows = await EventsAsync(id);
        await FollowedAsync(() => _b.Manager.GetStatus(id).State == ConnectionState.Disabled, "B follows");
        await _b.RecordedAsync(id);

        (await EventsAsync(id)).ShouldBe(rows);
        _b.States(id).ShouldBe([ConnectionState.Disabled]);
        _b.EventLog.Appended.ShouldBeEmpty();
    }

    [Fact]
    public async Task IRT_U_089_A_change_on_a_node_starts_from_the_current_row()
    {
        // Neither the creation nor the new version were seen by B yet.
        var id = await _a.CreateAsync();
        (await _b.Manager.StopAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        await UpdateOnAAsync(id, new ConnectionUpdate(Name: LocalizedName.Of("Renamed")));
        var current = (await _a.Repository.ListAsync(Ct)).Single();
        (await _b.Manager.UpdateAsync(id, new ConnectionUpdate(AutoImport: false), current.Version, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();

        current = (await _a.Repository.ListAsync(Ct)).Single();
        (current.Name.Default, current.Enabled, current.AutoImport).ShouldBe(("Renamed", false, false));

        (await _a.Manager.DeleteAsync(id, false, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();
        (await _b.Manager.StartAsync(id, Ct)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task IRT_U_090_Without_the_database_a_known_connection_is_taken_over_and_missed_changes_are_read_later()
    {
        var id = await KnownToBothAsync();
        _outage.Down = true;
        _ownsB.Gain(id, 5);
        await _b.WaitForAsync(id, ConnectionState.Connected);

        await UpdateOnAAsync(id, new ConnectionUpdate(Settings: ConnectionHarness.Json("""{ "host": "second.local", "port": 443 }""")));
        var other = await _a.CreateAsync("Other");
        var reads = _outage.Reads;
        await FollowedAsync(() => _outage.Reads >= reads + 3, "B tries again");
        Host(id).ShouldBe("acme.local");
        _b.Logs.WithEventId(1871).Count().ShouldBe(1);

        _outage.Down = false;
        await FollowedAsync(() => _b.Host.Created.Count == 2 && _ownsB.Declared.Contains(other), "B reads what it missed");
        Host(id).ShouldBe("second.local");
    }

    [Fact]
    public async Task IRT_U_091_A_hanging_database_delays_a_takeover_only_shortly_and_a_loss_meanwhile_counts()
    {
        var kept = await KnownToBothAsync("Kept");
        var lost = await KnownToBothAsync("Lost");
        _outage.Hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ownsB.Gain(kept, 5);
        _ownsB.Gain(lost, 6);
        _ownsB.Lose(lost);
        _b.Host.Created.ShouldBeEmpty();

        await FollowedAsync(() => _b.Manager.GetStatus(kept).State == ConnectionState.Connected, "B runs it as it knows it");
        _outage.Hang.SetResult();
        _outage.Hang = null;
        await FollowedAsync(() => _outage.Idle, "the reads ended");
        _b.Host.Created.Count.ShouldBe(1);
        _b.Manager.GetStatus(lost).State.ShouldBe(ConnectionState.Configured);
    }

    private async Task<ConnectionId> KnownToBothAsync(string name = "Acme")
    {
        var id = await _a.CreateAsync(name);
        await FollowedAsync(() => _b.Manager.Get(id).IsSuccess, "B knows " + name);
        return id;
    }

    private Task FollowedAsync(Func<bool> condition, string because) => _b.AdvanceUntilAsync(condition, Step, because);

    private async Task UpdateOnAAsync(ConnectionId id, ConnectionUpdate update) =>
        (await _a.Manager.UpdateAsync(id, update, (await _a.Repository.GetAsync(id, Ct))!.Version, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();

    private string? Host(ConnectionId id) => _b.Host.Connections.Last(c => c.Id == id).Settings.GetProperty("host").GetString();

    private async Task<IReadOnlyList<ConnectionEvent>> EventsAsync(ConnectionId id) =>
        await _a.Repository.ListEventsAsync(id, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, Ct);

    /// <summary>A database that fails or hangs when the test says so.</summary>
    private sealed class Outage(InMemoryConnectionRepository inner) : IConnectionRepository
    {
        private int _reads;
        private int _running;

        public volatile bool Down;

        public volatile TaskCompletionSource? Hang;

        public int Reads => Volatile.Read(ref _reads);

        public bool Idle => Volatile.Read(ref _running) == 0;

        public Task<IReadOnlyList<Connection>> ListAsync(CancellationToken ct) => RunAsync(() => inner.ListAsync(ct), ct);

        public Task<IReadOnlyDictionary<ConnectionId, long>> ListVersionsAsync(CancellationToken ct) => RunAsync(() => inner.ListVersionsAsync(ct), ct);

        public Task<Connection?> GetAsync(ConnectionId id, CancellationToken ct) => RunAsync(() => inner.GetAsync(id, ct), ct);

        public Task InsertAsync(Connection connection, CancellationToken ct) => inner.InsertAsync(connection, ct);

        public Task<Connection?> UpdateAsync(Connection connection, long expectedVersion, CancellationToken ct) => inner.UpdateAsync(connection, expectedVersion, ct);

        public Task<Result> DeleteAsync(ConnectionId id, Func<System.Data.Common.DbConnection, System.Data.Common.DbTransaction, CancellationToken, Task<Result>>? first,
            CancellationToken ct) => inner.DeleteAsync(id, first, ct);

        public Task AppendEventAsync(ConnectionEvent connectionEvent, CancellationToken ct) => inner.AppendEventAsync(connectionEvent, ct);

        public Task<IReadOnlyList<ConnectionEvent>> ListEventsAsync(ConnectionId id, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            inner.ListEventsAsync(id, from, to, ct);

        public Task<int> PurgeEventsAsync(DateTimeOffset before, CancellationToken ct) => inner.PurgeEventsAsync(before, ct);

        public Task<ConnectionEvent?> GetLastEventAsync(ConnectionId id, CancellationToken ct) => inner.GetLastEventAsync(id, ct);

        private async Task<T> RunAsync<T>(Func<Task<T>> read, CancellationToken ct)
        {
            Interlocked.Increment(ref _reads);
            Interlocked.Increment(ref _running);
            try
            {
                if (Hang is { } hang)
                {
                    await hang.Task.WaitAsync(ct);
                }

                return Down ? throw new InvalidOperationException("The database is down.") : await read();
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }
    }
}
