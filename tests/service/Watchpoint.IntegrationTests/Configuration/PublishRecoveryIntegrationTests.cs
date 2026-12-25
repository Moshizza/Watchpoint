using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Publish;
using Watchpoint.Configuration.Internal.Storage;
using Watchpoint.Host.Modules;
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
