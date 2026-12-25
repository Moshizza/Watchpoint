using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Rights;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Scheduling;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using RegistryChangeContext = Watchpoint.Registry.Contracts.ChangeContext;

namespace Watchpoint.IntegrationTests.Configuration;

[Trait("layer", "I")]
[Trait("spec", "SYN")]
public sealed class SynopticTopicClusterTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SYN_I_004_A_publish_and_a_move_made_on_one_node_reach_an_open_plan_on_another()
    {
        var users = new RightsCopyIntegrationTests.TestDirectory();
        var admin = users.Add("admin", admin: true);
        var guard = users.Add("guard");
        var options = new NodeOptions([new RightsModule(), new FilesModule(), new ConfigurationModule(), new SynopticsModule()], new Dictionary<string, string?>(), services =>
        {
            services.TryAddSingleton<IConfigurationAuthorizer, AllowAll>();
            services.AddScheduling();
            services.TryAddSingleton<IRightsUserLookup>(users);
            services.TryAddSingleton<ICopyDirectory>(users);
            services.TryAddSingleton<IUserBulkActions, RightsCopyIntegrationTests.NoBulkActions>();
        },
        // After the modules: the node is one of a cluster, and follows what the others write.
        services =>
        {
            services.AddSingleton<IWorkOwnership>(new RightsIntegrationTests.Clustered());

            // As the host's API module does: the hub resyncs the subscriptions of a user whose rights changed.
            services.AddSingleton<IRightsChangedSink, ResyncOnRights>();
        });
        await using var first = await ConnectionNode.StartAsync(postgres, "syn-i004", options, Ct);

        var (buildingA, buildingB, server, door) = (LocationId.New(), LocationId.New(), ServerId.New(), DeviceId.New());
        var writer = first.Services.GetRequiredService<IRegistryWriter>();
        async Task WriteAsync(params RegistryChange[] changes)
        {
            var written = await writer.ApplyAsync(new RegistryChangeBatch(changes), new RegistryChangeContext(null, "test"), Ct);
            written.IsSuccess.ShouldBeTrue(written.IsSuccess ? null : written.Error.Code.Value);
        }

        await WriteAsync(
            new RegistryChange.UpsertLocation(new Location(buildingA, first.Root, LocalizedName.Of("A"), LocationKind.Building, "", 0, null, null, null, 0, 0)),
            new RegistryChange.UpsertLocation(new Location(buildingB, first.Root, LocalizedName.Of("B"), LocationKind.Building, "", 0, null, null, null, 1, 0)),
            new RegistryChange.UpsertServer(new Server(server, new TypeRef(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value), ConnectionId.New(),
                null, "srv-1", null, "Server", buildingA, [], new Dictionary<string, WpValue>(), true, false, 0)),
            new RegistryChange.UpsertDevice(new Device(door, new TypeRef(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value), server, null, "door",
                LocalizedName.Of("door"), "door", buildingA, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(),
                null, true, false, false, default, 0)));
        await first.Services.GetRequiredService<IGrantStore>().ReplaceAsync(guard,
            [new RightGrant(RightGrantId.New(), guard, PermissionCode.FromTrusted("operate.devices.view"), GrantScope.All with { Everything = false, LocationsSubtree = [buildingA] },
                null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin)], Ct);

        var (plan, layer) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var element = Guid.CreateVersion7();

        async Task PublishAsync(EntryOperation operation, int x)
        {
            var content = JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                id = plan,
                kind = "plan",
                name = new { en = "Ground floor" },
                location = buildingB.Value,
                canvas = new { width = 1000, height = 1000 },
                layers = new[] { new { id = layer, name = new { en = "Devices" } } },
                elements = new[] { new { id = element, type = "device", layer, device = door.Value, x, y = 100 } },
            });
            var drafts = first.Services.GetRequiredService<IDraftService>();
            var draft = (await drafts.CreateAsync(LocalizedName.Of("Plan"), admin, Ct)).Value;
            var entry = new EntryRequest(new ConfigObjectRef("synoptics.document", plan), operation,
                operation == EntryOperation.Create ? null : await VersionAsync(), content);
            draft = (await drafts.SetEntryAsync(draft.Id, admin, draft.Version, entry, Ct)).Value.Draft;
            var published = await first.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, admin, draft.Version, null, null, Ct);
            published.IsSuccess.ShouldBeTrue(published.IsSuccess ? null : published.Error.Code.Value + Environment.NewLine + first.Problems());
        }

        Task<long> VersionAsync() => first.ScalarAsync<long>("SELECT version FROM wp_synoptics.documents WHERE id = @id", Ct, ("id", plan));

        await PublishAsync(EntryOperation.Create, 100);
        await using var second = await first.StartAnotherAsync(Ct);
        await using var client = await LiveClient.StartAsync(second.BaseAddress, TestApi.UserToken(guard, false), HttpTransportType.WebSockets, Ct);
        (await client.SubscribeAsync("synoptics", $$"""{"ids":["{{plan}}"]}""", "s1", Ct)).Error.ShouldBeNull();
        await Eventually.UntilAsync(() => client.SnapshotItems<SynopticLiveItem>("s1") is { Count: 1 }, TestTimeouts.Container, "the plan", ct: Ct);

        await PublishAsync(EntryOperation.Update, 500);
        var version = await VersionAsync();
        await Eventually.UntilAsync(() => client.Deltas<SynopticLiveItem>("s1").Any(d => d.Item.Version == version), TestTimeouts.Container,
            "the publish of the other node" + second.Problems(), ct: Ct);

        // The door goes to a building the guard does not see: the other node resyncs, and nothing of the plan is left.
        var stored = first.Registry.GetDevice(door).Value;
        await WriteAsync(new RegistryChange.UpsertDevice(stored with { LocationId = buildingB }, stored.Version));
        await Eventually.UntilAsync(() => client.Resyncs.Any(r => r.SubscriptionId == "s1") && client.SnapshotItems<SynopticLiveItem>("s1") is { Count: 0 },
            TestTimeouts.Container, "the move DBG moved=" + (second.Registry.GetDevice(door).Value.LocationId == buildingB) + " resyncs=" + client.Resyncs.Count
                + " snap=" + client.SnapshotItems<SynopticLiveItem>("s1")?.Count + " logs=" + string.Join(';', second.Logs.Entries.Where(e => e.Category.Contains("Rights") || e.Category.Contains("Registry")).Select(e => e.RenderedMessage).TakeLast(12)), ct: Ct);
    }

    private sealed class ResyncOnRights(ILiveHubControl live) : IRightsChangedSink
    {
        public void RightsChanged(IReadOnlyCollection<UserId> users)
        {
            foreach (var user in users)
            {
                live.RightsChanged(user);
            }
        }
    }

    private sealed class AllowAll : IConfigurationAuthorizer
    {
        public ValueTask<bool> IsAllowedAsync(UserId user, PermissionCode permission, ConfigObjectRef? scope, CancellationToken ct) => ValueTask.FromResult(true);
    }
}
