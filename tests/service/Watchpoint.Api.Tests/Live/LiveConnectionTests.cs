using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Live;
using Watchpoint.Api.Internal.Live.Topics;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Api.Tests.Live;

public sealed class LiveConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task API_U_034_Unknown_topic_gives_an_error_result()
    {
        await using var h = new LiveHarness([new ScriptTopic("devices", true)]);

        var result = await h.SubscribeAsync("nope");

        result.Error.ShouldNotBeNull().Code.ShouldBe("api.live.topic_unknown");
        result.SubscriptionId.ShouldBe("s1");
    }

    [Fact]
    public async Task API_U_035_Invalid_filter_gives_field_errors()
    {
        var topic = new ScriptTopic("devices", true)
        {
            Validate = f => f.TryGetProperty("ids", out _) ? null : Watchpoint.Api.Contracts.ApiErrors.LiveFilterInvalid([Watchpoint.Kernel.Results.FieldError.Create("/ids", Watchpoint.Kernel.Results.CommonErrorCodes.ValueRequired)]),
        };
        await using var h = new LiveHarness([topic]);

        var malformed = await h.SubscribeAsync("devices", "{ not json");
        var missing = await h.SubscribeAsync("devices", "{}");
        var ok = await h.SubscribeAsync("devices", """{"ids":[]}""");

        malformed.Error.ShouldNotBeNull().Code.ShouldBe("api.live.filter_invalid");
        malformed.Error.Fields.ShouldContain(f => f.Path == "/");
        missing.Error.ShouldNotBeNull().Fields.ShouldContain(f => f.Path == "/ids");
        ok.Error.ShouldBeNull();
    }

    [Fact]
    public async Task IDN_U_168_While_sessions_cannot_be_confirmed_open_subscriptions_go_on_until_the_token_ends()
    {
        var (devices, drafts) = (new ScriptTopic("devices", true, operationRead: true), new ScriptTopic("drafts", true));
        await using var h = new LiveHarness([devices, drafts]);
        (await h.SubscribeAsync("devices", id: "d1")).Error.ShouldBeNull();
        (await h.SubscribeAsync("drafts", id: "c1")).Error.ShouldBeNull();

        h.Sessions.MayMissRevocations = true;

        (await h.SubscribeAsync("devices", id: "d2")).Error.ShouldBeNull();
        (await h.SubscribeAsync("drafts", id: "c2")).Error.ShouldNotBeNull().Code.ShouldBe("identity.sessions.unconfirmed");
        var update = await h.Connection.UpdateAsync("c1", new SubscriptionRequest("drafts", "{}", null, "c1", LiveHarness.Epoch), TestContext.Current.CancellationToken);
        update.Error.ShouldNotBeNull().Code.ShouldBe("identity.sessions.unconfirmed");
        devices.Subscriptions[0].Push(2, "door", 1);
        await h.Client.WaitForAsync(_ => h.Client.Deltas("d1").Length == 1, "an open subscription goes on");
        h.Aborted.ShouldBeFalse();

        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(10), () => h.Aborted, maxSteps: 90);
        h.Client.Of<ClosingMessage>().ShouldHaveSingleItem().Reason.ShouldBe("tokenExpired");
    }

    [Fact]
    public async Task API_U_036_Fifty_subscriptions_per_connection()
    {
        await using var h = new LiveHarness([new ScriptTopic("devices", true)]);
        for (var i = 0; i < 50; i++)
        {
            (await h.SubscribeAsync("devices", id: "s" + i)).Error.ShouldBeNull();
        }

        var result = await h.SubscribeAsync("devices", id: "s50");

        result.Error.ShouldNotBeNull().Code.ShouldBe("api.live.too_many_subscriptions");
        result.Error.Args["max"].ShouldBe("50");
        await h.Connection.UnsubscribeAsync("s0");
        (await h.SubscribeAsync("devices", id: "again")).Error.ShouldBeNull();
    }

    [Fact]
    public async Task API_U_036_Topic_limit_per_connection_is_enforced()
    {
        await using var h = new LiveHarness([new ScriptTopic("devices", true, maxPerConnection: 2)]);
        (await h.SubscribeAsync("devices", id: "a")).Error.ShouldBeNull();
        (await h.SubscribeAsync("devices", id: "b")).Error.ShouldBeNull();

        (await h.SubscribeAsync("devices", id: "c")).Error.ShouldNotBeNull().Code.ShouldBe("api.live.too_many_subscriptions");
    }

    [Fact]
    public async Task API_U_052_Permission_of_the_topic_is_required()
    {
        var topic = new ScriptTopic("connections", true, PermissionCode.FromTrusted("config.connections.view"));
        await using var user = new LiveHarness([topic]);
        await using var admin = new LiveHarness([topic], admin: true);

        (await user.SubscribeAsync("connections")).Error.ShouldNotBeNull().Code.ShouldBe("common.forbidden");
        (await admin.SubscribeAsync("connections")).Error.ShouldBeNull();
    }

    [Fact]
    public async Task API_U_036_Snapshot_chunks_carry_the_sequence()
    {
        var topic = new ScriptTopic("devices", true);
        await using var h = new LiveHarness([topic]);
        var result = await h.SubscribeAsync("devices");
        result.Resumed.ShouldBeFalse();
        result.Sequence.ShouldBe(1);
        await h.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Any(), "snapshot");
        topic.Subscriptions[0].Sink.SendSnapshot(9, [.. Enumerable.Range(0, 1200).Select(i => (object)new TestDelta("d" + i, []))]);

        await h.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Count() == 4, "three more chunks");

        var chunks = h.Client.Of<SnapshotMessage>().Skip(1).ToList();
        chunks.Select(c => (c.Chunk, c.ChunkCount, c.Sequence)).ShouldBe([(0, 3, 9L), (1, 3, 9L), (2, 3, 9L)]);
        chunks.Sum(c => LiveSerializer.Deserialize<TestDelta>(c.ItemsMsgPack).Length).ShouldBe(1200);
    }

    [Fact]
    public async Task API_U_041_Resume_is_reported_without_a_snapshot_at_connection_level()
    {
        await using var h = new LiveHarness([new ScriptTopic("devices", true)]);

        var result = await h.SubscribeAsync("devices", resumeFrom: 41);

        result.Resumed.ShouldBeTrue();
        result.Sequence.ShouldBe(41);
        h.Client.Of<SnapshotMessage>().ShouldBeEmpty();
    }

    [Fact]
    public async Task API_U_040_UpdateSubscription_reaches_the_subscription_and_unknown_ids_fail()
    {
        var topic = new ScriptTopic("devices", true);
        await using var h = new LiveHarness([topic]);
        await h.SubscribeAsync("devices", """{"ids":[]}""");

        var ok = await h.Connection.UpdateAsync("s1", new SubscriptionRequest("devices", """{"ids":["x"]}""", null, null), Ct);
        var unknown = await h.Connection.UpdateAsync("zz", new SubscriptionRequest("devices", "{}", null, null), Ct);

        ok.Error.ShouldBeNull();
        topic.Subscriptions[0].Filter.GetProperty("ids").GetArrayLength().ShouldBe(1);
        unknown.Error.ShouldNotBeNull().Code.ShouldBe("api.live.subscription_unknown");
    }

    [Fact]
    public async Task API_U_036_Unsubscribe_disposes_the_subscription()
    {
        var topic = new ScriptTopic("devices", true);
        await using var h = new LiveHarness([topic]);
        await h.SubscribeAsync("devices");

        await h.Connection.UnsubscribeAsync("s1");

        topic.Subscriptions[0].Disposed.ShouldBeTrue();
        h.Connection.SubscriptionCount.ShouldBe(0);
    }

    [Fact]
    public async Task API_U_043_Coalescing_merges_deltas_of_the_same_key_and_keeps_sequence_order()
    {
        var topic = new ScriptTopic("devices", true);
        await using var h = new LiveHarness([topic], o => o.MessagesPerSecond = 1);
        await h.SubscribeAsync("devices");
        await h.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Any(), "the snapshot used the first second");
        var sub = topic.Subscriptions[0];

        sub.Push(2, "A", "t", 1);
        sub.Push(3, "B", "t", 5);
        sub.Push(4, "A", "p", 2);
        sub.Push(5, "A", "t", 9);
        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(1), () => h.Client.Messages is var m && m.OfType<DeltaMessage>().Any());
        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(1), () => h.Client.Messages is var m && m.OfType<DeltaMessage>().Count() == 2);

        var deltas = h.Client.Of<DeltaMessage>().ToList();
        deltas.Select(d => d.Sequence).ShouldBe([3L, 5L]);
        var items = h.Client.Deltas("s1");
        items[0].Id.ShouldBe("B");
        items[1].Id.ShouldBe("A");
        items[1].Changed.ShouldBe(new Dictionary<string, int> { ["t"] = 9, ["p"] = 2 });
    }

    [Fact]
    public async Task API_U_063_The_items_of_a_delta_batch_travel_in_one_message()
    {
        var topic = new ScriptTopic("aggregates", true);
        await using var h = new LiveHarness([topic]);
        await h.SubscribeAsync("aggregates");

        topic.Subscriptions[0].Sink.Delta(2, new TestBatch([new TestDelta("A", []), new TestDelta("B", [])]), "all");
        await h.Client.WaitForAsync(m => m.OfType<DeltaMessage>().Any(), "the batch");

        h.Client.Of<DeltaMessage>().Single().Sequence.ShouldBe(2);
        h.Client.Deltas("s1").Select(d => d.Id).ShouldBe(["A", "B"]);
    }

    [Fact]
    public async Task API_U_044_Non_coalescable_messages_stay_in_order()
    {
        var topic = new ScriptTopic("events", false);
        await using var h = new LiveHarness([topic], o => o.MessagesPerSecond = 1);
        await h.SubscribeAsync("events");
        await h.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Any(), "snapshot");
        var sub = topic.Subscriptions[0];

        sub.Push(2, "A", 1);
        sub.Push(3, "A", 2);
        sub.Push(4, "A", 3);

        // Wait for all three, not one per step: a step can land while a send is in flight, so two may arrive at once.
        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(1), () => h.Client.Of<DeltaMessage>().Count() >= 3);
        await h.Client.WaitForAsync(m => m.OfType<DeltaMessage>().Count() >= 3, "the three deltas");

        h.Client.Of<DeltaMessage>().Select(d => d.Sequence).ShouldBe([2L, 3L, 4L]);
        h.Client.Deltas("s1").Select(d => d.Changed["v"]).ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task API_U_045_Overflow_resyncs_coalescable_subscriptions()
    {
        var topic = new ScriptTopic("devices", true);
        await using var h = new LiveHarness([topic], o =>
        {
            o.MessagesPerSecond = 1;
            o.OutboundQueueMax = 5;
        });
        await h.SubscribeAsync("devices");
        await h.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Any(), "snapshot");
        var sub = topic.Subscriptions[0];

        // The topic reads its data: what it sends meanwhile must not reach the client, which does not know yet that it missed something.
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sub.BeforeResync = () => read.Task;

        for (var i = 0; i < 8; i++)
        {
            sub.Push(10 + i, "k" + i, i);
        }

        await h.Client.WaitForAsync(_ => sub.Resyncs.Count == 1, "resync requested");
        sub.Resyncs.ShouldBe(["overflow"]);
        for (var i = 0; i < 4; i++)
        {
            h.Time.Advance(TimeSpan.FromSeconds(1));
            await Real.PauseAsync(20);
        }

        h.Client.Messages.ShouldHaveSingleItem().ShouldBeOfType<SnapshotMessage>();

        read.SetResult();
        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(1), () => h.Client.Of<SnapshotMessage>().Count() == 2);
        sub.Push(20, "after", 1);
        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(1), () => h.Client.Of<DeltaMessage>().Any());

        h.Client.Messages.Select(m => m.GetType()).ShouldBe([typeof(SnapshotMessage), typeof(ResyncMessage), typeof(SnapshotMessage), typeof(DeltaMessage)]);
        h.Client.Of<ResyncMessage>().Single().ShouldBe(new ResyncMessage("s1", "overflow"));
        h.Client.Of<DeltaMessage>().Single().Sequence.ShouldBe(20);
        h.Aborted.ShouldBeFalse();
    }

    [Fact]
    public async Task API_U_123_A_resync_after_an_overflow_that_fails_is_asked_again()
    {
        var topic = new ScriptTopic("devices", true);
        await using var h = new LiveHarness([topic], o =>
        {
            o.MessagesPerSecond = 1;
            o.OutboundQueueMax = 5;
        });
        await h.SubscribeAsync("devices");
        await h.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Any(), "snapshot");
        var sub = topic.Subscriptions[0];
        var attempts = 0;
        sub.BeforeResync = () => ++attempts < 3 ? throw new InvalidOperationException("The data cannot be read.") : Task.CompletedTask;

        for (var i = 0; i < 6; i++)
        {
            sub.Push(10 + i, "k" + i, i);
        }

        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(1), () => h.Client.Of<SnapshotMessage>().Count() == 2, maxSteps: 200);

        h.Client.Messages.Select(m => m.GetType()).ShouldBe([typeof(SnapshotMessage), typeof(ResyncMessage), typeof(SnapshotMessage)]);
        attempts.ShouldBe(3);
    }

    [Fact]
    public async Task API_U_124_A_subscription_that_takes_the_id_of_an_overflowed_one_starts_anew()
    {
        var topic = new ScriptTopic("devices", true);
        await using var h = new LiveHarness([topic], o =>
        {
            o.MessagesPerSecond = 1;
            o.OutboundQueueMax = 5;
        });
        await h.SubscribeAsync("devices");
        await h.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Any(), "snapshot");
        var old = topic.Subscriptions[0];
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.BeforeResync = () => read.Task;
        for (var i = 0; i < 6; i++)
        {
            old.Push(10 + i, "k" + i, i);
        }

        await h.Client.WaitForAsync(_ => old.Resyncs.Count == 1, "resync requested");

        await h.SubscribeAsync("devices");
        old.Push(30, "old", 1);
        topic.Subscriptions[1].Push(31, "new", 1);
        read.SetResult();
        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(1), () => h.Client.Of<DeltaMessage>().Any(), maxSteps: 200);

        h.Client.Messages.Select(m => m.GetType()).ShouldBe([typeof(SnapshotMessage), typeof(SnapshotMessage), typeof(DeltaMessage)]);
        h.Client.Of<DeltaMessage>().Single().Sequence.ShouldBe(31);
    }

    [Fact]
    public async Task API_U_125_A_topic_that_sends_no_resync_after_an_overflow_is_asked_again()
    {
        var topic = new ScriptTopic("devices", true);
        using var log = new LogCollector();
        await using var h = new LiveHarness([topic], Slow, logger: log.CreateLogger("live"));
        var sub = await OverflowAsync(h, topic, s => s.SilentResyncs = 2);

        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(1), () => h.Client.Of<SnapshotMessage>().Count() == 2, maxSteps: 200);

        sub.Resyncs.ShouldBe(["overflow", "overflow", "overflow"]);
        h.Client.Messages.Select(m => m.GetType()).ShouldBe([typeof(SnapshotMessage), typeof(ResyncMessage), typeof(SnapshotMessage)]);
        log.WithEventId(2016).Count().ShouldBe(2);
    }

    [Theory]
    [InlineData("overflow")]
    [InlineData("rightsChanged")]
    [InlineData("filterInvalidated")]
    public async Task API_U_126_A_snapshot_that_fails_after_its_resync_is_asked_again(string cause)
    {
        var topic = new ScriptTopic("devices", true);
        await using var h = new LiveHarness([topic], Slow);
        ScriptSubscription sub;
        if (cause == "overflow")
        {
            sub = await OverflowAsync(h, topic, s => s.FailingSnapshots = 2);
        }
        else
        {
            await h.SubscribeAsync("devices");
            sub = topic.Subscriptions[0];
            sub.FailingSnapshots = 2;
            if (cause == "rightsChanged")
            {
                h.Connection.RightsChanged();
            }
            else
            {
                sub.OnFilter = () => throw new TimeoutException();
                await Should.ThrowAsync<TimeoutException>(() => h.Connection.UpdateAsync("s1", new SubscriptionRequest("devices", "{}", null, null), Ct));
            }
        }

        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(1), () => h.Client.Of<SnapshotMessage>().Count() == 2, maxSteps: 200);

        h.Client.Messages[^1].ShouldBeOfType<SnapshotMessage>();
        sub.Resyncs.ShouldBe([cause, cause, cause]);
        h.Client.Of<ResyncMessage>().ShouldAllBe(m => m.Reason == cause);
    }

    [Fact]
    public async Task API_U_127_A_connection_that_ends_between_the_overflow_and_the_resync_loses_nothing()
    {
        var topic = new ScriptTopic("devices", true);
        topic.Changes.AddRange(Enumerable.Range(0, 8).Select(i => ((long)(10 + i), "k" + i, i)));
        long position;
        await using (var first = new LiveHarness([topic], Slow))
        {
            await OverflowAsync(first, topic, s => s.BeforeResync = () => new TaskCompletionSource().Task);
            for (var i = 0; i < 4; i++)
            {
                first.Time.Advance(TimeSpan.FromSeconds(1));
                await Real.PauseAsync(20);
            }

            position = first.Client.Messages.Max(m => m is DeltaMessage d ? d.Sequence : ((SnapshotMessage)m).Sequence);
        }

        await using var second = new LiveHarness([topic]);
        (await second.SubscribeAsync("devices", resumeFrom: position)).Resumed.ShouldBeTrue();

        await second.Client.WaitForAsync(m => m.OfType<DeltaMessage>().Any(d => d.Sequence == 17), "the last change");
        second.Client.Of<DeltaMessage>().Select(d => d.Sequence).ShouldBe([10, 11, 12, 13, 14, 15, 16, 17]);
    }

    private static void Slow(LiveOptions options)
    {
        options.MessagesPerSecond = 1;
        options.OutboundQueueMax = 5;
    }

    /// <summary>Subscribes, and sends eight changes at once: two more than the queue takes come after the overflow.</summary>
    private static async Task<ScriptSubscription> OverflowAsync(LiveHarness h, ScriptTopic topic, Action<ScriptSubscription> before)
    {
        await h.SubscribeAsync("devices");
        await h.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Any(), "snapshot");
        var sub = topic.Subscriptions[^1];
        before(sub);
        for (var i = 0; i < 8; i++)
        {
            sub.Push(10 + i, "k" + i, i);
        }

        return sub;
    }

    [Fact]
    public async Task API_U_046_Non_coalescable_overflow_closes_as_overloaded()
    {
        var topic = new ScriptTopic("events", false);
        await using var h = new LiveHarness([topic], o =>
        {
            o.MessagesPerSecond = 1;
            o.OutboundQueueMax = 5;
        });
        await h.SubscribeAsync("events");
        await h.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Any(), "snapshot");

        for (var i = 0; i < 8; i++)
        {
            topic.Subscriptions[0].Push(10 + i, "k", i);
        }

        await h.Client.WaitForAsync(m => m.OfType<ClosingMessage>().Any(), "closing");
        h.Client.Of<ClosingMessage>().Single().Reason.ShouldBe("overloaded");
        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromMilliseconds(50), () => h.Aborted, 100);
        h.Aborted.ShouldBeTrue();
        h.Client.Of<DeltaMessage>().ShouldBeEmpty();
    }

    [Fact]
    public async Task API_U_047_Message_rate_holds_the_excess_and_coalesces_it()
    {
        var topic = new ScriptTopic("devices", true);
        await using var h = new LiveHarness([topic], o => o.MessagesPerSecond = 500);
        await h.SubscribeAsync("devices");
        await h.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Any(), "snapshot");
        var sub = topic.Subscriptions[0];

        for (var i = 0; i < 700; i++)
        {
            sub.Push(10 + i, "k" + i, "a", i);
        }

        await h.Client.WaitForAsync(m => m.OfType<DeltaMessage>().Count() == 499, "499 deltas in the first second (the snapshot took one slot)");
        await Real.PauseAsync(50);
        h.Client.Of<DeltaMessage>().Count().ShouldBe(499);

        // The 201 held deltas absorb later updates of the same key instead of growing the queue.
        for (var i = 499; i < 700; i++)
        {
            sub.Push(1000 + i, "k" + i, "b", i);
        }

        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(1), () => h.Client.Messages is var m && m.OfType<DeltaMessage>().Count() == 700);
        await Real.PauseAsync(50);
        h.Client.Of<DeltaMessage>().Count().ShouldBe(700);
        var merged = h.Client.Deltas("s1").Last();
        merged.Changed.Keys.OrderBy(k => k).ShouldBe(["a", "b"]);
    }

    [Fact]
    public async Task API_U_048_Rights_changed_resyncs_every_subscription_of_the_user()
    {
        var devices = new ScriptTopic("devices", true);
        var user = UserId.New();
        await using var h = new LiveHarness([devices], user: user);
        await h.SubscribeAsync("devices", id: "a");
        await h.SubscribeAsync("devices", id: "b");
        var connections = new LiveConnections(h.Options, h.Metrics);
        connections.TryAdd(h.Connection).ShouldBeTrue();

        connections.RightsChanged(user);
        connections.RightsChanged(UserId.New());

        await h.Client.WaitForAsync(m => m.OfType<ResyncMessage>().Count() == 2, "two resyncs");
        h.Client.Of<ResyncMessage>().Select(r => (r.SubscriptionId, r.Reason)).OrderBy(r => r.SubscriptionId)
            .ShouldBe([("a", "rightsChanged"), ("b", "rightsChanged")]);
        devices.Subscriptions.ShouldAllBe(s => s.Resyncs.Count == 1);
    }

    [Fact]
    public async Task API_U_049_Revoked_session_closes_the_connection()
    {
        await using var h = new LiveHarness([new ScriptTopic("devices", true)]);

        h.Sessions.Revoked.Add(h.User.SessionId);
        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromSeconds(1), () => h.Client.Messages is var m && m.OfType<ClosingMessage>().Any());
        h.Client.Of<ClosingMessage>().Single().Reason.ShouldBe("sessionRevoked");
        await Real.AdvanceUntilAsync(h.Time, TimeSpan.FromMilliseconds(50), () => h.Aborted, 100);
        h.Aborted.ShouldBeTrue();
    }

    [Fact]
    public async Task API_U_049_Session_revoked_event_closes_only_that_session()
    {
        var session = SessionId.New();
        await using var mine = new LiveHarness([], session: session);
        await using var other = new LiveHarness([]);
        var connections = new LiveConnections(mine.Options, mine.Metrics);
        connections.TryAdd(mine.Connection).ShouldBeTrue();
        connections.TryAdd(new LiveConnection("c2", other.User, DateTimeOffset.MaxValue, other.Client, () => { }, new LiveDependencies(new Dictionary<string, ILiveTopic>(), other.Options, other.Time, other.Sessions, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, other.Metrics, LiveHarness.Epoch))).ShouldBeTrue();

        connections.SessionRevoked(session);

        await mine.Client.WaitForAsync(m => m.OfType<ClosingMessage>().Any(), "closing");
        mine.Client.Of<ClosingMessage>().Single().Reason.ShouldBe("sessionRevoked");
        other.Client.Of<ClosingMessage>().ShouldBeEmpty();
    }

    [Fact]
    public async Task API_U_116_A_session_with_several_connections_counts_once()
    {
        var session = SessionId.New();
        await using var first = new LiveHarness([], session: session);
        await using var other = new LiveHarness([]);
        var connections = new LiveConnections(first.Options, first.Metrics);
        connections.ConnectedSessions.ShouldBe(0);
        connections.TryAdd(first.Connection).ShouldBeTrue();
        connections.TryAdd(Another("c2", first)).ShouldBeTrue();
        connections.TryAdd(Another("c3", other)).ShouldBeTrue();
        connections.ConnectedSessions.ShouldBe(2);

        connections.Remove("c2");
        connections.ConnectedSessions.ShouldBe(2, "its other window is still open");
        connections.Remove(first.Connection.Id);
        connections.ConnectedSessions.ShouldBe(1);

        static LiveConnection Another(string id, LiveHarness h) => new(id, h.User, DateTimeOffset.MaxValue, h.Client, () => { }, new LiveDependencies(
            new Dictionary<string, ILiveTopic>(), h.Options, h.Time, h.Sessions, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, h.Metrics, LiveHarness.Epoch));
    }

    [Fact]
    public async Task API_U_105_A_maintenance_closes_only_the_connections_that_lose_access()
    {
        var closing = SessionId.New();
        await using var mine = new LiveHarness([], session: closing);
        await using var other = new LiveHarness([]);
        var connections = new LiveConnections(mine.Options, mine.Metrics);
        connections.TryAdd(mine.Connection).ShouldBeTrue();
        connections.TryAdd(new LiveConnection("c2", other.User, DateTimeOffset.MaxValue, other.Client, () => { }, new LiveDependencies(new Dictionary<string, ILiveTopic>(), other.Options, other.Time, other.Sessions, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, other.Metrics, LiveHarness.Epoch))).ShouldBeTrue();

        connections.MaintenanceStarted(_ => false);
        connections.MaintenanceStarted(session => session == closing);

        await mine.Client.WaitForAsync(m => m.OfType<ClosingMessage>().Any(), "closing");
        mine.Client.Of<ClosingMessage>().Single().Reason.ShouldBe("maintenance");
        other.Client.Of<ClosingMessage>().ShouldBeEmpty();
    }

    [Fact]
    public async Task API_U_095_The_closing_message_gets_a_short_time_to_arrive_before_the_cut()
    {
        await using var h = new LiveHarness([]);

        h.Connection.Close("sessionRevoked");
        await h.Client.WaitForAsync(m => m.OfType<ClosingMessage>().Any(), "closing");
        h.Time.Advance(LiveConnection.ClosingGrace - TimeSpan.FromMilliseconds(1));
        await Real.PauseAsync();
        h.Aborted.ShouldBeFalse("handed over is not received yet");

        // In steps: the timer of the cut starts in the background, maybe after the first one. All together less than the life of the token.
        await Real.AdvanceUntilAsync(h.Time, LiveConnection.ClosingGrace, () => h.Aborted, maxSteps: 2_000);
        h.Aborted.ShouldBeTrue("the cut");

        // A client that leaves on the message is gone before: nothing is left to cut.
        var left = new LiveHarness([]);
        left.Connection.Close("sessionRevoked");
        await left.Client.WaitForAsync(m => m.OfType<ClosingMessage>().Any(), "closing");
        await left.DisposeAsync();
        left.Time.Advance(TimeSpan.FromSeconds(5));
        await Real.PauseAsync();
        left.Aborted.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task API_U_096_A_client_that_does_not_read_is_cut_all_the_same(bool heldUpByDelta)
    {
        var topic = new ScriptTopic("devices", true);
        await using var h = new LiveHarness([topic]);
        await h.SubscribeAsync("devices");
        await h.Client.WaitForAsync(m => m.OfType<SnapshotMessage>().Any(), "snapshot");
        var reads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Client.Reads = reads.Task;
        try
        {
            if (heldUpByDelta)
            {
                topic.Subscriptions[0].Push(10, "k", 1);
                await Real.PauseAsync();
            }

            h.Connection.Close("sessionRevoked");
            await Real.PauseAsync();
            h.Time.Advance(LiveConnection.ClosingGrace);

            await Watchpoint.Testing.Async.Eventually.UntilAsync(() => h.Aborted, because: "the cut does not wait for the client", ct: Ct);
            h.Client.Of<ClosingMessage>().ShouldBeEmpty();
        }
        finally
        {
            reads.SetCanceled(Ct); // what the abort does to a pending send
        }
    }

    [Fact]
    public async Task API_U_050_Shutdown_sends_closing_to_every_connection()
    {
        await using var a = new LiveHarness([]);
        await using var b = new LiveHarness([]);
        var connections = new LiveConnections(a.Options, a.Metrics);
        connections.TryAdd(a.Connection).ShouldBeTrue();
        connections.TryAdd(new LiveConnection("c2", b.User, DateTimeOffset.MaxValue, b.Client, () => { }, new LiveDependencies(new Dictionary<string, ILiveTopic>(), b.Options, b.Time, b.Sessions, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, b.Metrics, LiveHarness.Epoch))).ShouldBeTrue();

        connections.CloseAll("shutdown");

        await a.Client.WaitForAsync(m => m.OfType<ClosingMessage>().Any(), "closing a");
        a.Client.Of<ClosingMessage>().Single().Reason.ShouldBe("shutdown");
    }

    [Fact]
    public async Task API_U_033_Token_expiry_closes_after_the_grace_and_renewal_extends_the_connection()
    {
        await using var expiring = new LiveHarness([]);
        await using var renewed = new LiveHarness([]);
        renewed.Connection.RenewToken(renewed.Time.GetUtcNow().AddHours(1));

        var start = expiring.Time.GetUtcNow();
        for (var i = 0; i < 700 && !expiring.Client.Of<ClosingMessage>().Any(); i++)
        {
            expiring.Time.Advance(TimeSpan.FromSeconds(1));
            renewed.Time.Advance(TimeSpan.FromSeconds(1));
            await Real.PauseAsync(2);
        }

        await expiring.Client.WaitForAsync(m => m.OfType<ClosingMessage>().Any(), "closing");
        expiring.Client.Of<ClosingMessage>().Single().Reason.ShouldBe("tokenExpired");
        (expiring.Time.GetUtcNow() - start).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMinutes(11), "token lifetime 10 min plus the 60 s grace");
        await Real.PauseAsync();
        renewed.Client.Of<ClosingMessage>().ShouldBeEmpty();
    }

    [Fact]
    public async Task API_U_054_System_topic_delivers_state_changes_and_notices()
    {
        var info = new Watchpoint.Api.Contracts.SystemInfo(Guid.NewGuid(), "node", "development", "1.0", [], []);
        await using var h = new LiveHarness([]);
        var connections = new LiveConnections(h.Options, h.Metrics);
        var system = new LiveSystemState(info, connections);
        await using var h2 = new LiveHarness([new SystemTopic(system)]);
        connections.TryAdd(h2.Connection).ShouldBeTrue();

        var result = await h2.SubscribeAsync("system");
        system.SetMaintenance(true);
        system.PublishNotice(new NoticeMessage("maintenance.soon", new Dictionary<string, string> { ["in"] = "5" }, "warning"));

        result.Error.ShouldBeNull();
        await h2.Client.WaitForAsync(m => m.OfType<NoticeMessage>().Any() && m.OfType<DeltaMessage>().Any(), "notice and delta");
        var snapshot = LiveSerializer.Deserialize<SystemStateDto>(h2.Client.Of<SnapshotMessage>().Single().ItemsMsgPack).Single();
        snapshot.ShouldBe(new SystemStateDto(info.NodeId, "node", "1.0", false, null));
        LiveSerializer.Deserialize<SystemStateDto>(h2.Client.Of<DeltaMessage>().Single().ItemsMsgPack).Single().Maintenance.ShouldBeTrue();
        h2.Client.Of<NoticeMessage>().Single().Code.ShouldBe("maintenance.soon");
    }

    [Fact]
    public async Task API_U_053_Jobs_topic_pushes_progress_of_own_jobs_only()
    {
        using var registry = new Watchpoint.Api.Internal.Jobs.JobRegistry(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<Watchpoint.Api.Internal.Jobs.JobRegistry>.Instance);
        var gate = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        await using var h = new LiveHarness([new JobsTopic(registry)]);
        var job = registry.Start("test.job", h.User.UserId, async (progress, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            progress.Report(40, "test.half");
            await finish.Task.WaitAsync(ct);
            return Watchpoint.Kernel.Results.Result.Success<System.Text.Json.JsonElement?>(null);
        });
        var foreign = registry.Start("test.other", UserId.New(), (_, _) => gate.Task.ContinueWith(_ => Watchpoint.Kernel.Results.Result.Success<System.Text.Json.JsonElement?>(null), Ct));

        var result = await h.SubscribeAsync("jobs", $$"""{"ids":["{{job.Id}}","{{foreign.Id}}"]}""");
        gate.SetResult();

        result.Error.ShouldBeNull();
        // Deltas of one job coalesce: wait for the progress delta before letting the job finish.
        await h.Client.WaitForAsync(m => m.OfType<DeltaMessage>().Any(d => LiveSerializer.Deserialize<JobStatusDto>(d.ItemsMsgPack).Any(j => j.Progress == 40)), "job progress");
        finish.SetResult();
        await h.Client.WaitForAsync(m => m.OfType<DeltaMessage>().Any(d => LiveSerializer.Deserialize<JobStatusDto>(d.ItemsMsgPack).Any(j => j.Status == "succeeded")), "job finished");
        var snapshot = LiveSerializer.Deserialize<JobStatusDto>(h.Client.Of<SnapshotMessage>().Single().ItemsMsgPack);
        snapshot.Select(j => j.Id).ShouldBe([job.Id]);
        var all = h.Client.Of<DeltaMessage>().SelectMany(d => LiveSerializer.Deserialize<JobStatusDto>(d.ItemsMsgPack)).ToList();
        all.ShouldAllBe(j => j.Id == job.Id);
        all.ShouldContain(j => j.Progress == 40 && j.ProgressMessageKey == "test.half");
    }

    [Fact]
    public async Task API_U_053_Jobs_topic_rejects_a_filter_without_ids()
    {
        using var registry = new Watchpoint.Api.Internal.Jobs.JobRegistry(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<Watchpoint.Api.Internal.Jobs.JobRegistry>.Instance);
        await using var h = new LiveHarness([new JobsTopic(registry)]);

        (await h.SubscribeAsync("jobs", "{}")).Error.ShouldNotBeNull().Code.ShouldBe("api.live.filter_invalid");
        (await h.SubscribeAsync("jobs", """{"ids":["x"]}""")).Error.ShouldNotBeNull().Fields.ShouldContain(f => f.Path == "/ids");
    }

    [Fact]
    public void API_U_055_MessagePack_round_trip_of_the_API_item_types()
    {
        var system = new SystemStateDto(Guid.NewGuid(), "n", "1.2.3", true, "licence.expiring");
        var job = new JobStatusDto(Guid.NewGuid(), "irt.discovery", "failed", 80, "key", "irt.fail", DateTimeOffset.Parse("2026-01-02T03:04:05+00:00", System.Globalization.CultureInfo.InvariantCulture));

        LiveSerializer.Deserialize<SystemStateDto>(LiveSerializer.SerializeItems([system])).ShouldBe([system]);
        var dated = system with { LicenceUntil = job.FinishedAt };
        LiveSerializer.Deserialize<SystemStateDto>(LiveSerializer.SerializeItems([dated])).ShouldBe([dated]);
        LiveSerializer.Deserialize<JobStatusDto>(LiveSerializer.SerializeItems([job])).ShouldBe([job]);
        // Schema snapshot: the positional keys are the wire contract.
        MessagePack.MessagePackSerializer.ConvertToJson(LiveSerializer.SerializeItems([system with { NodeId = Guid.Empty }]), LiveSerializer.Options, TestContext.Current.CancellationToken)
            .ShouldBe("""[["00000000-0000-0000-0000-000000000000","n","1.2.3",true,"licence.expiring",null,null]]""");
        MessagePack.MessagePackSerializer.ConvertToJson(LiveSerializer.SerializeItems([job with { Id = Guid.Empty, FinishedAt = null }]), LiveSerializer.Options, TestContext.Current.CancellationToken)
            .ShouldBe("""[["00000000-0000-0000-0000-000000000000","irt.discovery","failed",80,"key","irt.fail",null]]""");
    }
}
