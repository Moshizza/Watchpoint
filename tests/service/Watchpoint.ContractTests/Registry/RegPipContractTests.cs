using Shouldly;
using Watchpoint.Kernel.Text;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Registry;

/// <summary>REG → PIP (integration matrix §2.4): every applied registry batch reaches <c>WP_CFG</c> once, in revision order.</summary>
[Trait("layer", "C")]
[Trait("spec", "PIP")]
public sealed class RegPipContractTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_REG_PIP_C_001_Every_applied_batch_produces_exactly_one_registry_changed_record()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_REG_PIP_C_001_Every_applied_batch_produces_exactly_one_registry_changed_record), Ct,
            new ContractNodeOptions { Seed = false });
        var registry = node.Get<IRegistryReader>();
        var root = registry.Root();
        var server = Builders.Server(root);
        await node.ApplyAsync(new RegistryChange.UpsertServer(server));

        // Batches of different shapes; the revision each one produced and the entities it changed.
        var applied = new List<(long Revision, Guid[] Ids)>();
        for (var i = 0; i < 20; i++)
        {
            var location = Builders.Location(root, "L" + i);
            var device = Builders.Device(server.Id, location.Id);
            await node.ApplyAsync(new RegistryChange.UpsertLocation(location), new RegistryChange.UpsertDevice(device));
            applied.Add((registry.Revision, [location.Id.Value, device.Id.Value]));
            await node.ApplyAsync(new RegistryChange.PatchDevice(device.Id, new DevicePatch(Name: LocalizedName.Of("D" + i))));
            applied.Add((registry.Revision, [device.Id.Value]));
        }

        // A refused batch commits nothing and must publish nothing.
        var refused = await node.TryApplyAsync(new RegistryChange.UpsertDevice(Builders.Device(server.Id, root, "vendor.unknown")));
        refused.IsSuccess.ShouldBeFalse();

        var records = await WaitForRevisionAsync(node, registry.Revision);
        var revisions = records.Select(r => r.Body.Revision).ToList();
        revisions.ShouldBe(revisions.Distinct().ToList(), "one record per revision (no duplicate publish)");
        revisions.ShouldBe(Enumerable.Range(1, (int)registry.Revision).Select(r => (long)r).ToList(), "every committed revision, none for the refused batch");
        foreach (var (revision, ids) in applied)
        {
            var record = records.Single(r => r.Body.Revision == revision);
            record.Body.Changes.Select(c => c.Id).ShouldBe(ids, ignoreOrder: true);
            record.Record.Envelope.Kind.ShouldBe(RecordKinds.RegistryChanged);
        }
    }

    [Fact]
    public async Task X_REG_PIP_C_002_Record_order_equals_revision_order_under_concurrent_writes()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_REG_PIP_C_002_Record_order_equals_revision_order_under_concurrent_writes), Ct,
            new ContractNodeOptions { Seed = false });
        var registry = node.Get<IRegistryReader>();
        var root = registry.Root();
        var server = Builders.Server(root);
        await node.ApplyAsync(new RegistryChange.UpsertServer(server));

        // 8 writers × 25 batches at once.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < 25; i++)
            {
                await node.ApplyAsync(new RegistryChange.UpsertDevice(Builders.Device(server.Id, root, nativeId: $"w{w}-{i}")));
            }
        }, Ct)));
        registry.Revision.ShouldBeGreaterThanOrEqualTo(200);

        var records = await WaitForRevisionAsync(node, registry.Revision);
        var revisions = records.Select(r => r.Body.Revision).ToList();
        revisions.ShouldBe(Enumerable.Range(1, (int)registry.Revision).Select(r => (long)r).ToList(), "the stream order is the revision order, without gap");
        records.Select(r => r.Record.Sequence).ShouldBeInOrder(SortDirection.Ascending);
    }

    /// <summary>Reads <c>WP_CFG</c> until the outbox published <paramref name="revision"/>; the registry records in stream order.</summary>
    internal static async Task<List<(LogRecord Record, RegistryChangedBody Body)>> WaitForRevisionAsync(ContractNode node, long revision)
    {
        var types = node.Get<ILogRecordTypeRegistry>();
        List<(LogRecord, RegistryChangedBody)> records = [];
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            records = [];
            await foreach (var record in node.Get<IEventLogReader>().ReadGlobalAsync(LogStream.Cfg, 1, Ct))
            {
                if (record.Envelope.Kind == RecordKinds.RegistryChanged)
                {
                    records.Add((record, record.BodyAs<RegistryChangedBody>(types)));
                }
            }

            if (records.Count > 0 && records.Max(r => r.Item2.Revision) >= revision)
            {
                return records;
            }

            if (TimeProvider.System.GetElapsedTime(started) > TestTimeouts.Container)
            {
                throw new Watchpoint.Testing.TestAssertionException($"WP_CFG did not reach revision {revision} ({records.Count} records). {node.Problems()}");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, Ct);
        }
    }
}
