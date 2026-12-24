using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Live;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Api;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Health.Tests;

/// <summary>What the <c>health</c> topic puts on the wire (spec HLT §9; T9.05h).</summary>
[Trait("layer", "U")]
[Trait("spec", "HLT")]
public sealed class LiveWireTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HLT_U_060_The_snapshot_and_a_delta_of_the_health_topic_can_be_serialized()
    {
        var state = new HealthLiveState();
        state.Publish(Snapshot(HealthStatus.Ok, Item("a", HealthStatus.Ok), Item("b", HealthStatus.Ok)));
        var sink = new Capture();
        await using var subscription = (await new HealthTopic(state, null!).CreateAsync(null!, default, null, sink, Ct)).Value;
        await subscription.StartAsync(Ct);

        state.Publish(Snapshot(HealthStatus.Warning, Item("a", HealthStatus.Warning), Item("b", HealthStatus.Ok)));
        await Eventually.UntilAsync(() => sink.Deltas.Count == 1, ct: Ct);

        Should.NotThrow(() => LiveSerializer.SerializeItems(sink.Snapshots));
        Should.NotThrow(() => LiveSerializer.SerializeItems(sink.Deltas));

        var snapshot = Read(sink.Snapshots);
        snapshot.GetProperty("overall").GetString().ShouldBe("ok");
        snapshot.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ShouldBe(["a", "b"]);
        var delta = Read(sink.Deltas);
        delta.GetProperty("overall").GetString().ShouldBe("warning");
        // Only what changed travels.
        delta.GetProperty("changed").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetString().ShouldBe("a");
        delta.GetProperty("removed").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public void HLT_U_061_Deltas_that_wait_are_merged_into_one()
    {
        var first = HealthLiveItem.Of(HealthLiveState.Diff(null, Snapshot(HealthStatus.Ok, Item("a", HealthStatus.Ok), Item("b", HealthStatus.Ok))));
        var second = HealthLiveItem.Of(HealthLiveState.Diff(
            Snapshot(HealthStatus.Ok, Item("a", HealthStatus.Ok), Item("b", HealthStatus.Ok)), Snapshot(HealthStatus.Error, Item("a", HealthStatus.Error))));

        var merged = Read([first.Merge(second)]);

        merged.GetProperty("overall").GetString().ShouldBe("error");
        merged.GetProperty("changed").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetString().ShouldBe("a");
        merged.GetProperty("removed").EnumerateArray().Select(i => i.GetString()).ShouldBe(["b"]);
    }

    // The dashboard test reads the same file (health.test.tsx), so what the server writes is what the client decodes.
    [Fact]
    public async Task HLT_U_062_The_dashboard_is_tested_with_the_bytes_of_the_server()
    {
        var cpu = Item("node.cpu", HealthStatus.Ok);
        var state = new HealthLiveState();
        state.Publish(Snapshot(HealthStatus.Ok, cpu));
        var sink = new Capture();
        await using var subscription = (await new HealthTopic(state, null!).CreateAsync(null!, default, null, sink, Ct)).Value;
        await subscription.StartAsync(Ct);
        state.Publish(Snapshot(HealthStatus.Error, cpu with { Status = HealthStatus.Error }));
        await Eventually.UntilAsync(() => sink.Deltas.Count == 1, ct: Ct);

        var written = JsonElement.Parse(File.ReadAllText(Path.Combine(
            RepositoryRoot(), "src", "ui", "packages", "configuration", "src", "test-support", "health-live.json")));

        Convert.ToBase64String(LiveSerializer.SerializeItems(sink.Snapshots)).ShouldBe(written.GetProperty("snapshot").GetString());
        Convert.ToBase64String(LiveSerializer.SerializeItems(sink.Deltas)).ShouldBe(written.GetProperty("delta").GetString());
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CLAUDE.md")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("The repository root was not found.");
    }

    private static JsonElement Read(IReadOnlyList<object> items) => JsonElement.Parse(
        LiveSerializer.Deserialize<HealthLiveItem>(LiveSerializer.SerializeItems(items)).ShouldHaveSingleItem().Json);

    private static HealthSnapshot Snapshot(HealthStatus overall, params HealthItem[] items) =>
        new(DateTimeOffset.UnixEpoch, overall, [], items, []);

    private static HealthItem Item(string id, HealthStatus status) => new(
        id, HealthCategories.Node, new Message("health.items.cpu", new Dictionary<string, object?>()), status, [], null, null, DateTimeOffset.UnixEpoch);

    private sealed class Capture : ILiveSink
    {
        public List<object> Snapshots { get; } = [];

        public List<object> Deltas { get; } = [];

        public string SubscriptionId => "health";

        public void Snapshot(long sequence, IReadOnlyList<object> items, bool last) => Snapshots.AddRange(items);

        public void Delta(long sequence, object item, string? coalesceKey)
        {
            lock (Deltas)
            {
                Deltas.Add(item);
            }
        }

        public void Resync(string reason) => throw new InvalidOperationException(reason);
    }
}
