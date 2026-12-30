using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Shouldly;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Publish;
using Watchpoint.Configuration.Internal.Storage;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Cluster;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Scheduling;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

/// <summary>
/// Two nodes on one PostgreSQL, the first of which stops while it publishes (spec CFG §7.1, #555). It "stops" where a gate holds its publish and its
/// database connection is cut: that is what the second node sees of a node that is gone. Afterwards the gate opens, as if the first node had only been slow.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "CFG")]
public sealed class PublishRecoveryIntegrationTests(PostgresContainerFixture postgres)
{
    private static readonly UserId _alice = UserId.From(Guid.Parse("0a000000-0000-0000-0000-00000000a11c"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CFG_I_020_Another_node_settles_the_publish_of_a_node_that_stopped(bool scheduled, bool afterCommit)
    {
        var gate = new Gate(afterCommit);
        await using var first = await StartAsync("i020" + (scheduled ? "s" : "h") + (afterCommit ? "a" : "b"), gate);
        await using var second = await first.StartSecondAsync(Options(null), Ct);
        var room = Guid.CreateVersion7();
        var draft = await DraftAsync(first, room);
        var publisher = first.Services.GetRequiredService<DraftPublisher>();
        Task publishing;
        if (scheduled)
        {
            (await publisher.PublishDraftAsync(draft.Id, _alice, draft.Version, "at night", DateTimeOffset.UtcNow.AddHours(1), Ct)).Value.Status.ShouldBe(DraftStatus.Scheduled);
            publishing = publisher.FireAsync(draft.Id, CancellationToken.None).AsTask();
        }
        else
        {
            publishing = publisher.PublishDraftAsync(draft.Id, _alice, draft.Version, "now", null, CancellationToken.None);
        }

        await gate.Reached.WaitAsync(TestTimeouts.Container, Ct);
        (await StatusAsync(second, draft)).ShouldBe(DraftStatus.Publishing);

        // The first node is only slow: its lock keeps the other away.
        var recovery = second.Services.GetRequiredService<PublishRecovery>();
        await recovery.RunAsync(Ct);
        (await StatusAsync(second, draft)).ShouldBe(DraftStatus.Publishing);

        // It is gone. (Only in this database: other tests publish on the same server at the same time.)
        const string Kill = """
            SELECT count(pg_terminate_backend(pid)) FROM pg_locks
            WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND ((classid::bigint << 32) | objid::bigint) = @key
            """;
        (await second.ScalarAsync<long>(Kill, Ct, ("key", PostgresPublishStore.PublishLockKey))).ShouldBe(1);
        await Eventually.UntilAsync(async () =>
        {
            await recovery.RunAsync(Ct);
            return await StatusAsync(second, draft) != DraftStatus.Publishing;
        }, TestTimeouts.Container, "the lock ends with the connection", ct: Ct);

        var settled = await LoadAsync(second, draft);
        var live = scheduled || afterCommit;
        settled.Status.ShouldBe(live ? DraftStatus.Published : DraftStatus.Open);
        settled.Problems.Select(p => p.Code).ShouldBe(live ? [] : [ConfigurationErrors.PublishInterrupted]);

        // In the database: the registry of a running node does not follow the publishes of another yet (CFG §7.2, M9).
        (await second.ScalarAsync<long>("SELECT count(*) FROM wp_registry.locations WHERE id = @id", Ct, ("id", room))).ShouldBe(live ? 1 : 0);
        (await second.ScalarAsync<string>("SELECT string_agg(comment, ',') FROM wp_config.versions", Ct)).ShouldBe(live ? (scheduled ? "at night" : "now") : null);

        // It was not gone after all: it changes nothing any more.
        gate.Open();
        await publishing.WaitAsync(TestTimeouts.Container, Ct).ContinueWith(_ => { }, TaskScheduler.Default);
        (await LoadAsync(second, draft)).Version.ShouldBe(settled.Version);
        (await second.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(live ? 1 : 0);

        // The lock is free again: what is open can be published.
        if (!live)
        {
            (await second.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, _alice, settled.Version, "again", null, Ct)).Value.Status.ShouldBe(DraftStatus.Published);
            second.Registry.GetLocation(LocationId.From(room)).IsSuccess.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task CFG_I_021_A_node_settles_at_its_start_what_was_left()
    {
        await using var node = await StartAsync("i021", null);
        var draft = await DraftAsync(node, Guid.CreateVersion7());
        var quick = await DraftAsync(node, Guid.CreateVersion7());
        await node.ScalarAsync<object>("UPDATE wp_config.drafts SET status = 'Publishing', hidden = (id = @quick) WHERE id IN (@id, @quick)", Ct,
            ("id", draft.Id.Value), ("quick", quick.Id.Value));

        await node.RestartAsync(Ct);

        await Eventually.UntilAsync(async () => await StatusAsync(node, draft) == DraftStatus.Open, TestTimeouts.Container, "the first round", ct: Ct);
        await Eventually.UntilAsync(async () => await StatusAsync(node, quick) == DraftStatus.Discarded, TestTimeouts.Container, "a quick edit nobody sees", ct: Ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CFG_I_039_The_database_says_what_became_of_a_commit_whose_answer_was_lost(bool written)
    {
        await postgres.StartAsync(TestContext.Current.CancellationToken);
        await using var link = new CuttableLink(new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString).Port);
        var options = Options(null) with
        {
            Settings = new Dictionary<string, string?> { ["Database:Databases:default:Host"] = "127.0.0.1", ["Database:Databases:default:Port"] = link.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        };
        await using var node = await ConnectionNode.StartAsync(postgres, "cfg-i039" + (written ? "w" : "n"), options, Ct);
        var room = Guid.CreateVersion7();
        var draft = await DraftAsync(node, room);

        // The commit of a version waits in the database until the test lets it go.
        const long Pause = 899;
        await using var test = new NpgsqlConnection(node.Database.ConnectionString);
        await test.OpenAsync(Ct);
        await ExecuteAsync(test, $"""
            CREATE FUNCTION public.pause() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_advisory_xact_lock_shared({Pause}); RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER pause AFTER INSERT ON wp_config.versions DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION public.pause();
            SELECT pg_advisory_lock({Pause});
            """);
        var publishing = node.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, _alice, draft.Version, "once", null, Ct);
        await WaitsForAsync(node, Pause);

        if (written)
        {
            // The connection breaks; the database does not notice and goes on with the commit.
            link.Cut = true;
            link.Cut = false;
            await WaitsForAsync(node, PostgresPublishStore.PublishLockKey);
        }
        else
        {
            await ExecuteAsync(test, $"SELECT pg_terminate_backend(pid) FROM pg_locks WHERE {Waiting}", ("key", Pause));
        }

        await ExecuteAsync(test, $"SELECT pg_advisory_unlock({Pause})");
        var result = await publishing.WaitAsync(TestTimeouts.Container, Ct);

        var after = await LoadAsync(node, draft);
        node.Registry.GetLocation(LocationId.From(room)).IsSuccess.ShouldBe(written);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_registry.locations WHERE id = @id", Ct, ("id", room))).ShouldBe(written ? 1 : 0);
        if (written)
        {
            result.Value.ShouldBe(new PublishOutcome(DraftStatus.Published, 1));
            after.Status.ShouldBe(DraftStatus.Published);
        }
        else
        {
            result.Error.Code.Value.ShouldBe(ConfigurationErrors.PublishDatabaseLost);
            (after.Status, after.Problems.Single().Code).ShouldBe((DraftStatus.Open, ConfigurationErrors.PublishDatabaseLost));
            (await node.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, _alice, after.Version, "again", null, Ct)).Value.Status.ShouldBe(DraftStatus.Published);
            node.Registry.GetLocation(LocationId.From(room)).IsSuccess.ShouldBeTrue("the node still writes");
        }

        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(1);
    }

    /// <summary>The sessions of this database that wait for the advisory lock <c>@key</c>.</summary>
    private const string Waiting = "locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) "
        + "AND ((classid::bigint << 32) | objid::bigint) = @key";

    private static Task WaitsForAsync(ConnectionNode node, long key) => Eventually.UntilAsync(
        async () => await node.ScalarAsync<long>($"SELECT count(*) FROM pg_locks WHERE {Waiting}", Ct, ("key", key)) == 1, TestTimeouts.Container, $"somebody waits for {key}", ct: Ct);

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<Draft> LoadAsync(ConnectionNode node, Draft draft) => (await node.Services.GetRequiredService<IDraftRepository>().GetAsync(draft.Id, Ct))!;

    private static async Task<DraftStatus> StatusAsync(ConnectionNode node, Draft draft) => (await LoadAsync(node, draft)).Status;

    private static async Task<Draft> DraftAsync(ConnectionNode node, Guid room)
    {
        var drafts = node.Services.GetRequiredService<IDraftService>();
        var draft = (await drafts.CreateAsync(LocalizedName.Of("Room"), _alice, Ct)).Value;
        var content = JsonDocument.Parse($$"""{"name":{"default":"Room"},"kind":"room","parentId":"{{node.Root.Value}}"}""").RootElement;
        return (await drafts.SetEntryAsync(draft.Id, _alice, draft.Version, new EntryRequest(new ConfigObjectRef("registry.location", room), EntryOperation.Create, null, content), Ct)).Value.Draft;
    }

    private static NodeOptions Options(Gate? gate) => new([new ConfigurationModule()], new Dictionary<string, string?>(), services =>
    {
        services.TryAddSingleton<IConfigurationAuthorizer, AllowAll>();
        services.AddScheduling();
    }, gate is null ? null : services =>
    {
        services.RemoveAll<IConfigApplier>();
        services.AddSingleton<IConfigApplier>(sp => new GatedApplier(ActivatorUtilities.CreateInstance<RegistryConfigApplier>(sp), gate));
    });

    private Task<ConnectionNode> StartAsync(string name, Gate? gate) => ConnectionNode.StartAsync(postgres, "cfg-" + name, Options(gate), Ct);

    private sealed class Gate(bool afterCommit)
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Open() => _open.TrySetResult();

        public Task PassAsync(bool committed)
        {
            if (committed != afterCommit)
            {
                return Task.CompletedTask;
            }

            _reached.TrySetResult();
            return _open.Task;
        }
    }

    private sealed class GatedApplier(RegistryConfigApplier inner, Gate gate) : IConfigApplier
    {
        public string Module => inner.Module;

        public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
            ConfigApplyContext context, CancellationToken ct)
        {
            var prepared = await inner.PrepareApplyAsync(entries, connection, transaction, context, ct);
            await gate.PassAsync(committed: false);
            return prepared;
        }

        public async ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
        {
            await gate.PassAsync(committed: true);
            await inner.CompleteApplyAsync(applied, context, ct);
        }

        public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct) => inner.AbortApplyAsync(context, ct);

        public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct) => inner.ReloadAsync(objects, ct);
    }

    private sealed class AllowAll : IConfigurationAuthorizer
    {
        public ValueTask<bool> IsAllowedAsync(UserId user, PermissionCode permission, ConfigObjectRef? scope, CancellationToken ct) => ValueTask.FromResult(true);
    }
}
