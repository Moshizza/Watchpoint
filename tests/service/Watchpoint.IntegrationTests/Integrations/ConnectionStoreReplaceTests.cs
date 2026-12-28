using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>A conditional write to the connection store while other nodes write (IRT §8, IHO §10): real PostgreSQL.</summary>
[Trait("layer", "I")]
[Trait("spec", "IRT")]
public sealed class ConnectionStoreReplaceTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_I_022_One_of_several_nodes_replaces_a_store_value_it_knows()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i022", Ct);
        var id = (await node.Connections.CreateAsync(ConnectionIntegrationTests.Relay(node, "Relay-Pa55word-2026", startNow: false),
            ConnectionIntegrationTests.Context, Ct)).Value;
        var repository = node.Services.GetRequiredService<IConnectionStoreRepository>();

        // Each has its own store, as each node has.
        async Task<byte[]> RaceAsync(int from, params byte[][] known)
        {
            var won = await Task.WhenAll(Enumerable.Range(from, 8).Select(i => Task.Run(async () =>
            {
                using var store = new ConnectionStore(id, repository, NullLogger.Instance);
                return (Wrote: (byte)i, Done: await store.ReplaceAsync("cursor", new[] { (byte)i }, known, Ct));
            }, Ct)));
            var stored = (await repository.LoadAsync(id, Ct))["cursor"];
            stored.ShouldBe([won.Where(w => w.Done).ShouldHaveSingleItem().Wrote]);
            return stored;
        }

        var first = await RaceAsync(10, [[]]);
        await repository.SetAsync(id, "cursor", [1], Ct);

        // Other values than before: a node that wrote the known one again could rightly be replaced by the next.
        await RaceAsync(20, SHA256.HashData([1]), SHA256.HashData(first));

        using var late = new ConnectionStore(id, repository, NullLogger.Instance);
        (await late.ReplaceAsync("cursor", null, [SHA256.HashData([1])], Ct)).ShouldBeFalse();
        (await late.ReplaceAsync("cursor", null, [SHA256.HashData((await late.GetAsync("cursor", Ct))!)], Ct)).ShouldBeTrue();
        (await repository.LoadAsync(id, Ct)).ShouldNotContainKey("cursor");
    }
}
