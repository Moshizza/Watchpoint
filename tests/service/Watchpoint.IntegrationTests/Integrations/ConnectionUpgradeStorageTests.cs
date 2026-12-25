using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Documents;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>The stored upgrades under writers that race, as two nodes of a cluster do (IRT §11, T4.09): real PostgreSQL.</summary>
[Trait("layer", "I")]
[Trait("spec", "IRT")]
public sealed class ConnectionUpgradeStorageTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_I_016_One_of_several_writers_starts_an_upgrade_and_one_wins_each_version()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i016", Ct);
        var connection = (await node.Connections.CreateAsync(ConnectionIntegrationTests.Relay(node, "Relay-Pa55word-2026", startNow: false),
            ConnectionIntegrationTests.Context, Ct)).Value;
        var upgrades = (IConnectionUpgradeRepository)node.Services.GetRequiredService<IConnectionRepository>();
        UpgradeRun Run() => new(Guid.CreateVersion7(), connection, new SemVersion(1, 0, 0), new SemVersion(1, 1, 0), UpgradePhase.Requested, DateTimeOffset.UtcNow);

        var started = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => upgrades.TryInsertAsync(Run(), Ct), Ct)));
        started.Count(s => s).ShouldBe(1, "the others find one under way, none fails");

        var run = (await upgrades.GetLatestAsync(connection, Ct))!;
        var written = await Task.WhenAll(Enumerable.Range(1, 8).Select(i => Task.Run(() => upgrades.TryUpdateAsync(run with { Starts = i }, Ct), Ct)));
        written.Count(w => w is not null).ShouldBe(1, "one writer per version");
        var stored = (await upgrades.GetLatestAsync(connection, Ct))!;
        stored.Version.ShouldBe(run.Version + 1);
        stored.Starts.ShouldBe(written.Single(w => w is not null)!.Starts);
        (await upgrades.TryUpdateAsync(run with { Starts = 9 }, Ct)).ShouldBeNull("a version read before is stale");

        // The row and the record change together: with either one stale, neither does.
        var repository = node.Services.GetRequiredService<IConnectionRepository>();
        var row = (await repository.GetAsync(connection, Ct))!;
        (await upgrades.TrySwitchAsync(row with { PackageVersion = new SemVersion(1, 1, 0) }, row.Version, run, Ct)).ShouldBeNull();
        (await repository.GetAsync(connection, Ct))!.PackageVersion.ShouldBe(row.PackageVersion);
        var finished = stored with
        {
            Phase = UpgradePhase.RolledBack,
            FinishedAt = DateTimeOffset.UtcNow,
            OldSettings = row.Settings,
            Store = new Dictionary<string, byte[]> { ["cursor"] = [1, 2] },
            SecretsPending = true,
        };
        var switched = (await upgrades.TrySwitchAsync(row, row.Version, finished, Ct)).ShouldNotBeNull();
        var pending = (await upgrades.ListSecretsPendingAsync(Ct)).ShouldHaveSingleItem();
        pending.Store["cursor"].ShouldBe(new byte[] { 1, 2 });
        pending.Version.ShouldBe(switched.Run.Version);
        (await upgrades.ListOpenAsync(Ct)).ShouldBeEmpty();
        (await upgrades.TryInsertAsync(Run(), Ct)).ShouldBeTrue("a finished one is no longer in the way");

        // A bulk upgrade: one writer per version there too, and its lists come back as written.
        var batches = (IUpgradeBatchRepository)repository;
        var user = UserId.New();
        var batch = new BatchRun(Guid.CreateVersion7(), PackageId.FromTrusted("vendor.relay"), new SemVersion(1, 1, 0), UpgradeBatchStatus.AwaitingApproval,
            [new BatchItem(connection.Value, UpgradeItemStatus.Pending) { WasConnected = true, Secrets = new() { ["apiKey"] = Guid.CreateVersion7() } }], user, DateTimeOffset.UtcNow)
        {
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(24),
            Neighbours = [Guid.CreateVersion7()],
        };
        await batches.InsertBatchAsync(batch, Ct);
        var moved = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => batches.TryUpdateBatchAsync(batch with { Status = UpgradeBatchStatus.Running }, Ct), Ct)));
        moved.Count(m => m is not null).ShouldBe(1);
        var read = (await batches.ListBatchRunsAsync(UpgradeBatchStatus.Running, Ct)).ShouldHaveSingleItem();
        read.Items.ShouldHaveSingleItem().Secrets.ShouldBe(batch.Items[0].Secrets);
        read.Neighbours.ShouldBe(batch.Neighbours);
        read.RequestedBy.ShouldBe(user);
        (await batches.ListOpenBatchesAsync(Ct)).ShouldHaveSingleItem();
        (await batches.TryUpdateBatchAsync(read with { Status = UpgradeBatchStatus.Completed, FinishedAt = DateTimeOffset.UtcNow, Items = [] }, Ct)).ShouldNotBeNull();
        (await batches.ListOpenBatchesAsync(Ct)).ShouldBeEmpty();

        // The purge keeps the newest event of a connection however old, and it is read without a time limit.
        var long40 = DateTimeOffset.UtcNow.AddDays(-40);
        await repository.AppendEventAsync(new ConnectionEvent(connection, long40.AddDays(-1), ConnectionState.Starting, null), Ct);
        await repository.AppendEventAsync(new ConnectionEvent(connection, long40, ConnectionState.Connected, null), Ct);
        await repository.PurgeEventsAsync(DateTimeOffset.UtcNow.AddDays(-30), Ct);
        (await repository.ListEventsAsync(connection, DateTimeOffset.MinValue, DateTimeOffset.UtcNow.AddDays(-30), Ct)).ShouldHaveSingleItem().State
            .ShouldBe(ConnectionState.Connected);
        (await repository.GetLastEventAsync(connection, Ct))!.State.ShouldBe(ConnectionState.Connected);

        // A failure that is not "one is under way" is not reported as that.
        await Should.ThrowAsync<Exception>(() => upgrades.TryInsertAsync(Run() with { Connection = ConnectionId.New() }, Ct));
    }
}
