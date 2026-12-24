using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Api;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Health.Tests;

/// <summary>The <c>health</c> topic loses no update (spec API §8.4; T1.25e).</summary>
[Trait("layer", "U")]
[Trait("spec", "API")]
public sealed class LiveOrderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HealthSnapshot Snapshot(HealthStatus overall) => new(DateTimeOffset.UnixEpoch, overall, [], [], []);

    [Fact]
    public async Task API_U_069_Health_changes_made_together_all_reach_the_client()
    {
        var state = new HealthLiveState();
        state.Publish(Snapshot(HealthStatus.Ok));
        var client = new LiveClientModel(_ => "health");
        await using var subscription = await StartAsync(state, client);

        using var held = client.HoldNextDelta();
        var first = Task.Run(() => state.Publish(Snapshot(HealthStatus.Warning)), Ct);
        await held.ReachedAsync();
        state.Publish(Snapshot(HealthStatus.Error));
        held.Release();
        await first;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 2, ct: Ct);
        client.Overtaken.ShouldBe(0);
        Shown(client).ShouldBe("error");
    }

    [Fact]
    public async Task API_U_065_A_health_change_during_the_snapshot_is_shown()
    {
        var state = new HealthLiveState();
        state.Publish(Snapshot(HealthStatus.Ok));
        var client = new LiveClientModel(_ => "health");

        using var held = client.HoldNextSnapshot();
        var starting = Task.Run(() => StartAsync(state, client), Ct);
        await held.ReachedAsync();
        state.Publish(Snapshot(HealthStatus.Error));
        held.Release();
        await using var subscription = await starting;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 1, ct: Ct);
        Shown(client).ShouldBe("error");
    }

    private static string? Shown(LiveClientModel client) =>
        JsonElement.Parse(client.Shown<HealthLiveItem>("health")!.Json).GetProperty("overall").GetString();

    private static async Task<ILiveSubscription> StartAsync(HealthLiveState state, LiveClientModel client)
    {
        // The service is only asked before the first publication.
        var subscription = (await new HealthTopic(state, null!).CreateAsync(null!, default, null, client, Ct)).Value;
        await subscription.StartAsync(Ct);
        return subscription;
    }
}
