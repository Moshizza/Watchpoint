using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Live;
using Xunit;

namespace Watchpoint.Api.Tests.Live;

/// <summary>
/// Live stream resume after node loss (spec CLU §7, API §8.4): live sequences are per process, so a client that lost its node
/// and reconnects elsewhere must get a snapshot, never a resume against another node's unrelated sequence range.
/// </summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class ClusterLiveResumeTests
{
    [Fact]
    public async Task CLU_U_058_Resume_with_a_sequence_from_another_node_gives_a_snapshot()
    {
        // Node A: the client follows the stream and keeps the last sequence and the epoch it came with.
        await using var a = new LiveHarness([new ScriptTopic("devices", true)], epoch: "node-a");
        var first = await a.SubscribeAsync("devices", feedEpoch: null);
        first.Error.ShouldBeNull();
        first.FeedEpoch.ShouldBe("node-a");

        // A is lost; node B serves the reconnect. Its topic could "resume" from 41 (an unrelated range of B's own feed).
        var topicB = new ScriptTopic("devices", true);
        await using var b = new LiveHarness([topicB], epoch: "node-b");
        var result = await b.SubscribeAsync("devices", resumeFrom: 41, feedEpoch: first.FeedEpoch);

        result.Error.ShouldBeNull();
        result.Resumed.ShouldBeFalse("A's sequence means nothing on B");
        result.FeedEpoch.ShouldBe("node-b", "the client keeps B's epoch for its next resume");
        topicB.Subscriptions.Single().ResumeFrom.ShouldBeNull("the topic is asked for a snapshot");
        await b.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Any(), "the snapshot on B");
    }

    [Fact]
    public async Task CLU_U_059_Resume_within_the_same_epoch_still_resumes_and_a_resume_without_an_epoch_does_not()
    {
        var topic = new ScriptTopic("devices", true);
        await using var h = new LiveHarness([topic]);

        var same = await h.SubscribeAsync("devices", id: "s1", resumeFrom: 41);
        var missing = await h.SubscribeAsync("devices", id: "s2", resumeFrom: 41, feedEpoch: null);

        same.Resumed.ShouldBeTrue("a reconnect to the same process loses nothing (API §8.4)");
        same.FeedEpoch.ShouldBe(LiveHarness.Epoch);
        missing.Resumed.ShouldBeFalse("without its epoch a sequence cannot be placed: snapshot, not a silent miss");
        topic.Subscriptions.Select(s => s.ResumeFrom).ShouldBe([41L, null]);
    }

    [Fact]
    public async Task CLU_U_060_Each_process_is_its_own_epoch_and_every_accepted_result_carries_it()
    {
        // Two processes (two nodes, or one node before and after a restart) never share an epoch.
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var metrics = new LiveMetrics(services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>());
        var one = new LiveConnections(new LiveOptions(), metrics);
        var two = new LiveConnections(new LiveOptions(), metrics);
        one.FeedEpoch.ShouldNotBeNullOrWhiteSpace();
        one.FeedEpoch.ShouldNotBe(two.FeedEpoch);

        // Subscribe and UpdateSubscription answers carry it; a refused one does not (nothing to resume from).
        await using var h = new LiveHarness([new ScriptTopic("devices", true)], epoch: one.FeedEpoch);
        (await h.SubscribeAsync("devices")).FeedEpoch.ShouldBe(one.FeedEpoch);
        var update = await h.Connection.UpdateAsync("s1", new SubscriptionRequest("devices", "{}", null, null), TestContext.Current.CancellationToken);
        update.Error.ShouldBeNull();
        update.FeedEpoch.ShouldBe(one.FeedEpoch);
        (await h.SubscribeAsync("nope", id: "s2")).FeedEpoch.ShouldBeEmpty();
    }
}
