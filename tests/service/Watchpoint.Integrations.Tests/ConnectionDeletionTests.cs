using System.Data.Common;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

/// <summary>A connection is deleted with its devices, or it is as before (spec IRT §7.1, #883).</summary>
public sealed class ConnectionDeletionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IRT_U_160_A_deletion_that_fails_leaves_the_connection_as_it_was_and_can_be_repeated(bool throws)
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        h.Registry.AddDevice(h.Registry.AddServer(id, "root"), "d1");
        h.Registry.OnPrepare = _ => throws ? throw new TimeoutException("The database is slow.") : RegistryErrors.WriteBusy();

        var deleting = () => h.Manager.DeleteAsync(id, deleteDevices: true, ConnectionHarness.Ctx, Ct);
        if (throws)
        {
            await Should.ThrowAsync<TimeoutException>(deleting);
        }
        else
        {
            (await deleting()).Error.Code.ShouldBe(RegistryErrors.WriteBusy().Code);
        }

        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        h.Manager.Get(id).Value.Enabled.ShouldBeTrue();
        h.Registry.GetServersOfConnection(id).Count.ShouldBe(1);
        h.Registry.Held.ShouldBe(0);
        h.Vault.Count.ShouldBe(1);
        h.Logs.Entries.ShouldContain(e => e.EventId == 1912);

        h.Registry.OnPrepare = null;
        (await deleting()).IsSuccess.ShouldBeTrue();
        h.Manager.Get(id).IsSuccess.ShouldBeFalse();
        (await h.Repository.GetAsync(id, Ct)).ShouldBeNull();
        h.Registry.GetServersOfConnection(id).ShouldBeEmpty();
        h.Vault.Count.ShouldBe(0);
    }

    [Fact]
    public async Task IRT_U_161_A_disabled_connection_whose_deletion_fails_stays_disabled()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync(startNow: false);
        h.Registry.AddServer(id, "root");
        h.Registry.OnPrepare = _ => RegistryErrors.WriteBusy();

        (await h.Manager.DeleteAsync(id, deleteDevices: true, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeFalse();

        h.Manager.Get(id).Value.Enabled.ShouldBeFalse();
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Disabled);
        h.Host.Created.ShouldBeEmpty();
    }

    [Fact]
    public async Task IRT_U_162_What_is_created_during_a_deletion_goes_too()
    {
        await using var h = new ConnectionHarness();
        var part = new TaskCompletionSource<Error?>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Registry.Reconciling = (_, _) => part.Task; // the database has the part: a stop does not take it back
        var id = await h.StartedAsync();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "the import runs", ct: Ct);

        var deleting = h.Manager.DeleteAsync(id, deleteDevices: true, ConnectionHarness.Ctx, Ct);
        await h.WaitForAsync(id, ConnectionState.Disabled);
        deleting.IsCompleted.ShouldBeFalse("a part of the import is being written");
        h.Registry.AddServer(id, "imported");

        // And one by another node, between the question which servers there are and the write.
        var others = 0;
        h.Registry.OnPrepare = _ =>
        {
            if (others++ == 0)
            {
                h.Registry.AddServer(id, "elsewhere");
            }

            return null;
        };
        part.SetResult(null);

        (await deleting).IsSuccess.ShouldBeTrue();
        others.ShouldBe(2);
        h.Registry.GetServersOfConnection(id).ShouldBeEmpty();
        h.Registry.Held.ShouldBe(0);
    }

    [Fact]
    public async Task IRT_U_182_A_connection_without_servers_is_deleted_with_the_first_ones_another_node_is_writing()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        var asked = 0;
        h.Registry.OnPrepare = _ =>
        {
            if (asked++ == 0)
            {
                h.Registry.AddDevice(h.Registry.AddServer(id, "root"), "d1"); // written before the deletion gets the registry
            }

            return null;
        };

        (await h.Manager.DeleteAsync(id, deleteDevices: true, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();

        asked.ShouldBe(2);
        h.Registry.GetServersOfConnection(id).ShouldBeEmpty();
        h.Registry.Held.ShouldBe(0);
    }

    [Fact]
    public async Task IRT_U_205_Who_deletes_a_connection_is_in_the_audit_with_what_went_with_it()
    {
        await using var h = new ConnectionHarness();
        var by = new ChangeContext(UserId.New(), "api");
        var id = await h.StartedAsync();
        h.Registry.AddDevice(h.Registry.AddServer(id, "root"), "d1");
        (await h.Manager.DeleteAsync(id, deleteDevices: false, by, Ct)).IsSuccess.ShouldBeFalse();
        var asked = 0;
        h.Registry.OnPrepare = _ =>
        {
            if (asked++ == 0)
            {
                h.Registry.AddDevice(h.Registry.AddServer(id, "other"), "d2"); // another node wrote it since this one looked
            }

            return null;
        };

        (await h.Manager.DeleteAsync(id, deleteDevices: true, by, Ct)).IsSuccess.ShouldBeTrue();
        (await h.Manager.DeleteAsync(id, deleteDevices: true, by, Ct)).IsSuccess.ShouldBeFalse();

        await Eventually.UntilAsync(() => h.Audit.Records.Count >= 2, because: "the entries are written", ct: Ct);
        var deleted = h.Audit.Records.Where(r => r.Action.Value == "integrations.connectionDeleted").ShouldHaveSingleItem();
        (deleted.Actor.Id, deleted.Objects.Single().Id, deleted.Severity, deleted.RecordId).ShouldBe((by.Actor!.Value.Value, id.Value, AuditSeverity.Sensitive, id.Value));
        (deleted.Details!.Value.GetProperty("servers").GetInt32(), deleted.Details.Value.GetProperty("devices").GetInt32()).ShouldBe((2, 2));
    }

    [Fact]
    public async Task IRT_U_183_A_connection_with_servers_is_not_deleted_without_them_and_runs_on()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        var root = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(root, "d1");
        h.Registry.AddDevice(root, "d2");

        var refused = (await h.Manager.DeleteAsync(id, deleteDevices: false, ConnectionHarness.Ctx, Ct)).Error;

        refused.Code.Value.ShouldBe(IntegrationErrors.ConnectionNotEmpty);
        refused.Kind.ShouldBe(ErrorKind.Conflict);
        refused.Args["servers"].ShouldBe(1);
        refused.Args["devices"].ShouldBe(2);
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Connected, "it was never stopped");
        h.Registry.GetServersOfConnection(id).Count.ShouldBe(1);
        h.Vault.Count.ShouldBe(1);
    }

    [Fact]
    public async Task IRT_U_184_A_server_that_arrives_during_a_deletion_without_devices_stops_it()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        h.Registry.OnCount = () =>
        {
            h.Registry.OnCount = null;
            h.Registry.AddDevice(h.Registry.AddServer(id, "elsewhere"), "d1"); // another node wrote it since this one looked
        };

        var refused = (await h.Manager.DeleteAsync(id, deleteDevices: false, ConnectionHarness.Ctx, Ct)).Error;

        refused.Code.Value.ShouldBe(IntegrationErrors.ConnectionNotEmpty);
        refused.Args["devices"].ShouldBe(1);
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        (await h.Repository.GetAsync(id, Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task IRT_U_185_The_status_says_that_a_connection_is_being_deleted_until_it_ends()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        h.Registry.AddServer(id, "root");
        var during = new List<bool>();
        h.Registry.OnPrepare = _ =>
        {
            during.Add(h.Manager.GetStatus(id).Deleting);
            return RegistryErrors.WriteBusy();
        };

        h.Manager.GetStatus(id).Deleting.ShouldBeFalse();
        (await h.Manager.DeleteAsync(id, deleteDevices: true, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeFalse();

        during.ShouldAllBe(d => d);
        during.ShouldNotBeEmpty();
        h.Manager.GetStatus(id).Deleting.ShouldBeFalse("it failed: the connection is there again");
    }

    [Fact]
    public async Task IRT_U_163_A_deletion_ends_when_the_person_who_asked_leaves()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        h.Registry.AddServer(id, "root");
        using var person = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        h.Registry.OnPrepare = _ =>
        {
            person.Cancel();
            return null;
        };

        (await h.Manager.DeleteAsync(id, deleteDevices: true, ConnectionHarness.Ctx, person.Token)).IsSuccess.ShouldBeTrue();

        h.Manager.Get(id).IsSuccess.ShouldBeFalse();
        h.Registry.GetServersOfConnection(id).ShouldBeEmpty();
    }

    [Fact]
    public async Task IRT_U_164_A_deletion_whose_answer_gets_lost_is_done()
    {
        var repository = new InMemoryConnectionRepository();
        await using var h = new ConnectionHarness { Repository = repository, Database = new TestDatabase(repository) { LosesAnswers = true } };
        var id = await h.StartedAsync();
        h.Registry.AddServer(id, "root");

        (await h.Manager.DeleteAsync(id, deleteDevices: true, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();

        h.Manager.Get(id).IsSuccess.ShouldBeFalse();
        h.Registry.GetServersOfConnection(id).ShouldBeEmpty();
        h.Registry.Held.ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IRT_U_169_A_deletion_nobody_can_ask_about_is_settled_when_the_database_answers(bool written)
    {
        var repository = new InMemoryConnectionRepository();
        var database = new TestDatabase(repository) { LosesAnswers = true, Writes = written, Away = true };
        await using var h = new ConnectionHarness { Repository = repository, Database = database };
        var id = await h.StartedAsync();

        await Should.ThrowAsync<IOException>(() => h.Manager.DeleteAsync(id, deleteDevices: true, ConnectionHarness.Ctx, Ct));
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        h.Manager.Get(id).IsSuccess.ShouldBeTrue("nobody knows yet");
        var asked = database.Asked;
        await h.AdvanceUntilAsync(() => database.Asked >= asked + 2, TimeSpan.FromSeconds(2), "it is asked again while the database is away");

        database.Away = false;
        var caughtUp = h.Registry.CaughtUp;
        asked = database.Asked;
        await h.AdvanceUntilAsync(() => database.Asked > asked && h.Manager.Get(id).IsSuccess != written && h.Vault.Count == (written ? 0 : 1), TimeSpan.FromSeconds(2),
            "the row says what became of it");

        (h.Registry.CaughtUp > caughtUp).ShouldBe(written, "the devices went with it, and are read again only then");
        asked = database.Asked;
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await h.SettledAsync();
        database.Asked.ShouldBe(asked, "it is settled");
        if (written)
        {
            await Eventually.UntilAsync(() => h.Audit.Records.Any(r => r.Action.Value == "integrations.connectionDeleted"), because: "it is in the audit when it is known", ct: Ct);
        }
        else
        {
            h.Audit.Records.ShouldNotContain(r => r.Action.Value == "integrations.connectionDeleted");
        }
    }

    [Fact]
    public async Task IRT_U_165_A_publish_that_holds_the_registry_gives_way_to_a_deletion()
    {
        var repository = new InMemoryConnectionRepository();
        await using var h = new ConnectionHarness { Repository = repository, Database = new TestDatabase(repository) };
        var id = await h.StartedAsync();
        h.Registry.AddServer(id, "root");
        using var registry = new SemaphoreSlim(0);
        using var waits = new SemaphoreSlim(0);
        h.Registry.OnPrepare = _ =>
        {
            waits.Release();
            registry.Wait(Ct);
            return null;
        };
        var deleting = Task.Run(() => h.Manager.DeleteAsync(id, deleteDevices: true, ConnectionHarness.Ctx, Ct), Ct);
        await waits.WaitAsync(Ct);

        var publishing = h.Manager.PrepareAsync([new ConnectionChange.UpdateConnection(id, new ConnectionUpdate(Enabled: false), 1)], ConnectionHarness.Ctx, null!, null!, Ct);
        await h.AdvanceUntilAsync(() => publishing.IsCompleted, TimeSpan.FromSeconds(5), "the publish does not wait for ever");

        var refused = await publishing;
        refused.IsSuccess.ShouldBeFalse();
        refused.Error.Code.ShouldBe(RegistryErrors.WriteBusy().Code);
        refused.Error.Kind.ShouldBe(ErrorKind.Conflict, "the draft is open again");
        registry.Release();
        (await deleting).IsSuccess.ShouldBeTrue();
    }

    /// <summary>A database that also takes publishes, and whose answer to a deletion can get lost.</summary>
    private sealed class TestDatabase(InMemoryConnectionRepository inner) : IConnectionRepository, IConnectionTransactionalRepository
    {
        public bool LosesAnswers { get; init; }

        /// <summary>Whether the deletion whose answer is lost was written.</summary>
        public bool Writes { get; init; } = true;

        /// <summary>Whether a question for one connection is answered.</summary>
        public bool Away { get; set; }

        public int Asked { get; private set; }

        public Task<Connection?> UpdateAsync(Connection connection, long expectedVersion, DbConnection db, DbTransaction transaction, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> DeleteAsync(ConnectionId id, long expectedVersion, DbConnection db, DbTransaction transaction, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<Connection>> ListAsync(CancellationToken ct) => inner.ListAsync(ct);

        public Task<IReadOnlyDictionary<ConnectionId, long>> ListVersionsAsync(CancellationToken ct) => inner.ListVersionsAsync(ct);

        public Task<Connection?> GetAsync(ConnectionId id, CancellationToken ct)
        {
            Asked++;
            return Away ? throw new IOException("The database is away.") : inner.GetAsync(id, ct);
        }

        public Task InsertAsync(Connection connection, CancellationToken ct) => inner.InsertAsync(connection, ct);

        public Task<Connection?> UpdateAsync(Connection connection, long expectedVersion, CancellationToken ct) => inner.UpdateAsync(connection, expectedVersion, ct);

        public async Task<Result> DeleteAsync(ConnectionId id, Func<DbConnection, DbTransaction, CancellationToken, Task<Result>>? first, CancellationToken ct)
        {
            var deleted = Writes ? await inner.DeleteAsync(id, first, ct) : Result.Success();
            return LosesAnswers ? throw new IOException("The connection was reset.") : deleted;
        }

        public Task AppendEventAsync(ConnectionEvent connectionEvent, CancellationToken ct) => inner.AppendEventAsync(connectionEvent, ct);

        public Task<IReadOnlyList<ConnectionEvent>> ListEventsAsync(ConnectionId id, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            inner.ListEventsAsync(id, from, to, ct);

        public Task<int> PurgeEventsAsync(DateTimeOffset before, CancellationToken ct) => inner.PurgeEventsAsync(before, ct);

        public Task<ConnectionEvent?> GetLastEventAsync(ConnectionId id, CancellationToken ct) => inner.GetLastEventAsync(id, ct);
    }
}
