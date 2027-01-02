using Npgsql;
using Shouldly;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Storage;

[Trait("layer", "I")]
[Trait("spec", "STO")]
public sealed class EventLogIdentityStoreTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task STO_I_018_The_streams_of_the_event_log()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(EventLogIdentityStoreTests), Ct);
        await using var source = NpgsqlDataSource.Create(db.ConnectionString);
        await using (var schema = source.CreateCommand(PostgresProvider.EmbeddedSql("state-tables.sql")))
        {
            await schema.ExecuteNonQueryAsync(Ct);
        }

        IEventLogIdentityStore store = new PostgresStateStore(new PostgresSource(source));
        var at = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var first = new EventLogIdentity("WP_LOG", 0, 100, 5, "a", at, null);

        (await store.ReadAsync("WP_LOG", Ct)).ShouldBeNull();
        (await store.TryWriteAsync(first, null, Ct)).ShouldBeTrue();
        (await store.TryWriteAsync(first with { Created = 200 }, null, Ct)).ShouldBeFalse();
        (await store.TryWriteAsync(first with { Sequence = 4 }, 0, Ct)).ShouldBeFalse();
        (await store.ReadAsync("WP_LOG", Ct)).ShouldBe(first);
        (await store.TryWriteAsync(first with { Created = 300, KnownAs = 100 }, 0, Ct)).ShouldBeTrue();
        (await store.ReadAsync("WP_LOG", Ct)).ShouldBe(first with { Created = 300, KnownAs = 100 });

        var replaced = first with { Generation = 1, Sequence = 2, Replaced = new EventLogReplacement(at, at, null) };
        (await store.TryWriteAsync(replaced, 0, Ct)).ShouldBeTrue();
        (await store.TryWriteAsync(replaced, 0, Ct)).ShouldBeFalse();
        (await store.AcknowledgeAsync("WP_LOG", 0, "op", at, Ct)).ShouldBeFalse();
        (await store.AcknowledgeAsync("WP_LOG", 1, "op", at, Ct)).ShouldBeTrue();
        (await store.AcknowledgeAsync("WP_LOG", 1, "op", at, Ct)).ShouldBeFalse();

        // Writing on in the same generation keeps the acknowledgement.
        (await store.TryWriteAsync(replaced with { Sequence = 9 }, 1, Ct)).ShouldBeTrue();
        (await store.ReadAsync("WP_LOG", Ct))!.Replaced.ShouldBe(replaced.Replaced with { AcknowledgedAt = at, AcknowledgedBy = "op" });

        (await store.TryClaimRecreationAsync("WP_LOG", at, at.AddMinutes(1), Ct)).ShouldBeTrue();
        (await store.TryClaimRecreationAsync("WP_LOG", at.AddSeconds(59), at.AddMinutes(2), Ct)).ShouldBeFalse();
        (await store.TryClaimRecreationAsync("WP_LOG", at.AddMinutes(1), at.AddMinutes(2), Ct)).ShouldBeTrue();
    }
}
