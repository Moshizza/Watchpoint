using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Model;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Pipeline.Internal.Partitions;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>
/// Observations in a cluster (spec PIP §8.1): two nodes with one log, one clock and one network between them. Node A runs the
/// connection; the partition of its door belongs to A, to B or to nobody.
/// </summary>
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class ForwardedObservationTests : IAsyncDisposable
{
    private readonly TestWorkOwnership _ownsA = new();
    private readonly TestWorkOwnership _ownsB = new();
    private readonly RecordingSubscriber _subscriberA = new("sta", 100);
    private readonly RecordingSubscriber _subscriberB = new("sta", 100);
    private readonly IngestHarness _a;
    private readonly IngestHarness _b;
    private readonly int _p;

    public ForwardedObservationTests()
    {
        _a = new IngestHarness(null, null, false, _ownsA, _subscriberA);
        _b = new IngestHarness(null, null, false, _ownsB, _a, null, _subscriberB);
        _p = Partitioning.Of(_a.Door);
        _subscriberA.Checkpoints[_p] = 0;
        _subscriberB.Checkpoints[_p] = 0;
        Connected(_ownsA, _ownsB, 5);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Fact]
    public async Task PIP_U_147_Nothing_is_sent_while_no_node_is_known_to_have_the_partition()
    {
        await StartAsync();
        var call = _a.IngestAsync(_a.PositionOf(_a.Door, "forced"));
        await PumpUntilAsync(() => _a.Logs.WithEventId(1671).Any());
        _a.Transport.Requests.ShouldBeEmpty();
        call.IsCompleted.ShouldBeFalse();

        await GainAsync(_b, _ownsB, 7);
        (await DoneAsync(call)).Accepted.ShouldBe(1);
        _a.Transport.Requests.ShouldAllBe(r => r.Request.Lease == 7);
    }

    [Fact]
    public async Task PIP_U_076_The_owner_of_the_partition_processes_what_another_node_reports_and_the_caller_gets_the_outcomes()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        var forced = _a.PositionOf(_a.Door, "forced");
        var alarm = _a.Event(_a.Door);
        _a.Log.Broker.PublishFault = (message, _) => message.MessageId == alarm.Id.ToString("D") ? Fakes.PublishFault.Rejected : Fakes.PublishFault.None;

        var first = await DoneAsync(_a.IngestAsync(_a.PositionOf(_a.Door, "open"), _a.PositionOf(_a.Door, "open"), alarm, forced));

        first.Counts().ShouldBe((2, 1, 0, 1));
        first.Rejected.Single().ObservationId.ShouldBe(alarm.Id);
        first.Rejected.Single().Error.Code.Value.ShouldBe(PipelineErrors.RecordInvalidCode);
        var temperature = _a.Property(_a.Door, IngestHarness.Temperature, WpValue.Decimal(21.5m)) with { SourceTime = _a.Time.GetUtcNow().AddSeconds(-3), CorrelatedCommand = TestIds.Of<CommandId>(4) };
        (await DoneAsync(_a.IngestAsync(temperature, _a.Health(_a.Door, Connectivity.Online, "tamper"), _a.Event(_a.Door)))).Counts().ShouldBe((3, 0, 0, 0));

        // The worker of B has them, in order and unchanged; A has nothing.
        _subscriberA.Records.ShouldBeEmpty();
        _subscriberB.Records.Select(r => r.Envelope.Kind).ShouldBe(["property", "property", "property", "health", "event"]);
        var record = _subscriberB.Records[2].Envelope;
        (record.Id, record.Src, record.Dev, record.Corr.Command, record.Origin.Id).ShouldBe(
            (temperature.Id, temperature.SourceTime, _a.Door, temperature.CorrelatedCommand, _a.Connection.Value));
        _b.PropertyBody(_subscriberB.Records[2]).Value.ShouldBe(WpValue.Decimal(21.5m));
        _a.Counter("watchpoint.pipeline.observations", "outcome", "accepted").ShouldBe(5);
        _b.Counter("watchpoint.pipeline.observations", "outcome", "accepted").ShouldBe(0, "counted once, where they were reported");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PIP_U_185_What_a_script_says_of_its_device_carries_the_script_on_either_node(bool elsewhere)
    {
        await StartAsync();
        await (elsewhere ? GainAsync(_b, _ownsB, 7) : GainAsync(_a, _ownsA, 7));
        var cause = new ScriptCause(TestIds.Of<ScriptId>(5), TestIds.Of<ScriptRunId>(6), 4);

        await DoneAsync(_a.IngestAsync(_a.PositionOf(_a.Door, "open") with { Script = cause }, _a.Health(_a.Door, Connectivity.Online) with { Script = cause }, _a.Event(_a.Door)));

        var records = (elsewhere ? _subscriberB : _subscriberA).Records.Select(r => r.Envelope).ToList();
        records.Select(r => r.Kind).ShouldBe(["property", "health", "event"]);
        records.Take(2).ShouldAllBe(r => r.Corr.Script == cause && r.Origin == new RecordOrigin(RecordOriginType.Script, cause.Id.Value));
        (records[2].Corr.Script, records[2].Origin.Type).ShouldBe((null, RecordOriginType.Connection));
    }

    [Fact]
    public async Task PIP_U_139_The_first_observation_of_a_quiet_site_does_not_wait_for_the_end_of_the_log()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        var contact = new TaskCompletionSource();
        _a.Log.Broker.Contact = contact.Task;

        try
        {
            var call = _a.IngestAsync(_a.Event(_a.Door));
            await PumpUntilAsync(() => call.IsCompleted);
            (await call).Accepted.ShouldBe(1, "the leader has heard from nobody yet");
        }
        finally
        {
            contact.SetResult();
        }
    }

    [Fact]
    public async Task PIP_U_077_Observations_wait_while_nobody_has_the_partition_and_then_arrive_once_and_in_order()
    {
        await StartAsync();
        _ownsA.HeldElsewhere(_p, 2); // By a node that is gone: nobody listens.
        string[] positions = ["open", "closed", "forced", "closed", "heldOpen"];
        var waiting = positions.Select(position => _a.IngestAsync(_a.PositionOf(_a.Door, position))).ToList();
        await Eventually.UntilAsync(() => !_a.Transport.Requests.IsEmpty, ct: Ct);
        waiting.ShouldAllBe(w => !w.IsCompleted);

        await GainAsync(_b, _ownsB, 7);
        await Eventually.UntilAsync(() => _a.Transport.Listens(_p), ct: Ct);
        foreach (var call in waiting)
        {
            (await _a.PumpAsync(call, TimeSpan.FromMilliseconds(100))).Accepted.ShouldBe(1);
        }

        Positions().ShouldBe(positions);

        // Then the partition comes to this node: its own worker takes them.
        _ownsB.Lose(_p);
        await _b.Router.OwnershipChangesApplied();
        var last = _a.IngestAsync(_a.PositionOf(_a.Door, "open"));
        await GainAsync(_a, _ownsA, 9);
        (await DoneAsync(last)).Accepted.ShouldBe(1);
        Positions().ShouldBe([.. positions, "open"]);
        _subscriberA.Records.Count.ShouldBe(6, "the records of B were replayed first");
    }

    [Fact]
    public async Task PIP_U_131_A_partition_that_comes_here_ends_the_wait_for_an_answer_of_its_former_owner()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        await Eventually.UntilAsync(() => _a.Transport.Listens(_p), ct: Ct);
        _a.Transport.Silent = true;
        var call = _a.IngestAsync(_a.Event(_a.Door));
        await Eventually.UntilAsync(() => _a.Records().Count == 1, ct: Ct);
        var asked = _a.Time.GetUtcNow();

        await _ownsB.HandOverAsync(_p, Ct);
        await _b.Router.OwnershipChangesApplied();
        await GainAsync(_a, _ownsA, 9);
        (await _a.PumpAsync(call, TimeSpan.FromMilliseconds(100))).Accepted.ShouldBe(1);

        (_a.Time.GetUtcNow() - asked).ShouldBeLessThan(TimeSpan.FromSeconds(3), "not the 5 s of the request");
        _a.Records().Count.ShouldBe(1, "what the former owner wrote is found in the log");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PIP_U_078_An_owner_that_stops_between_the_write_and_its_answer_costs_nothing_and_doubles_nothing(bool afterDuplicateWindow)
    {
        await StartAsync();
        await GainAsync(_a, _ownsA, 3);
        (await DoneAsync(_a.IngestAsync(_a.PositionOf(_a.Door, "open")))).Accepted.ShouldBe(1);
        _ownsA.Lose(_p);
        await _a.Router.OwnershipChangesApplied();
        await GainAsync(_b, _ownsB, 7);
        var b = _b.Router.RunningWorker(_p)!;

        // An event whose answer is late holds the lane, so that the next call goes in one request.
        var first = _a.Event(_a.Door);
        var held = true;
        _a.Transport.LoseAnswer = request => request.Items[0].Id != first.Id || Volatile.Read(ref held);
        var before = _a.IngestAsync(first);
        await Eventually.UntilAsync(() => !_a.Transport.Requests.IsEmpty, ct: Ct);

        // Unchanged, a change, an event, and back to the first value.
        var call = _a.IngestAsync(_a.PositionOf(_a.Door, "open"), _a.PositionOf(_a.Door, "forced"), _a.Event(_a.Door), _a.PositionOf(_a.Door, "open"));
        Volatile.Write(ref held, false);
        (await DoneAsync(before)).Accepted.ShouldBe(1);
        await PumpUntilAsync(() => _a.Records().Count == 5);
        _a.Transport.Requests.Last().Request.Items.Count.ShouldBe(4);

        // B is gone, and A gets the partition. After the duplicate window the log does not know the ids any more.
        _ownsB.Lose(_p);
        await _b.Router.OwnershipChangesApplied();
        _b.Router.RunningWorker(_p).ShouldBeNull();
        b.Stopped.IsCancellationRequested.ShouldBeTrue();
        if (afterDuplicateWindow)
        {
            _a.Log.Broker.ForgetIds();
        }

        await GainAsync(_a, _ownsA, 9);
        var result = await _a.PumpAsync(call, TimeSpan.FromMilliseconds(100));

        result.Counts().ShouldBe((3, 1, 0, 0));
        Positions().ShouldBe(["open", "forced", "open"]);
        _a.Records().Count(r => r.Envelope.Kind == RecordKinds.Event).ShouldBe(2);
        _a.Records().Select(r => r.Envelope.Id).ShouldBeUnique();
        _subscriberA.Records.Skip(1).Select(r => r.Sequence).ShouldBe([1, 2, 3, 4, 5], "each record once at the new owner");
    }

    [Fact]
    public async Task PIP_U_079_The_same_attempt_again_gets_the_answer_of_the_first()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);

        // The worker of B is busy: what arrives waits in its queue, longer than A waits for an answer.
        var busy = new TaskCompletionSource();
        var work = _b.Router.PostAsync(_p, _ => new ValueTask(busy.Task), Ct).AsTask();
        var call = _a.IngestAsync(_a.PositionOf(_a.Door, "open"), _a.PositionOf(_a.Door, "forced"));
        await PumpUntilAsync(() => _a.Transport.Requests.Count == 3, TimeSpan.FromSeconds(1));
        busy.SetResult();
        await work;
        (await DoneAsync(call)).Counts().ShouldBe((2, 0, 0, 0));

        _a.Transport.Requests.Take(3).Select(r => r.Request.Number).Distinct().Count().ShouldBe(1);
        _a.Log.Broker.PublishAttempts.Count.ShouldBe(2, "processed once");
        _subscriberB.Records.Count.ShouldBe(2);
    }

    [Fact]
    public async Task PIP_U_080_After_the_connection_moved_its_former_node_adds_events_but_no_values()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        (await DoneAsync(_a.IngestAsync(_a.PositionOf(_a.Door, "open")))).Accepted.ShouldBe(1);

        // B runs the connection now, with a newer token, and reads the door itself.
        _ownsA.Lose(_a.Connection);
        Connected(_ownsB, _ownsA, 6);
        (await DoneAsync(_b.IngestAsync(_b.PositionOf(_a.Door, "closed")))).Accepted.ShouldBe(1);

        var late = _a.PositionOf(_a.Door, "forced");
        var result = await DoneAsync(_a.IngestAsync(late, _a.Event(_a.Door)));

        result.Accepted.ShouldBe(1);
        (result.Rejected.Single().ObservationId, result.Rejected.Single().Error.Code.Value).ShouldBe((late.Id, PipelineErrors.ObservationSupersededCode));
        Positions().ShouldBe(["open", "closed"]);
        _a.Records().Count(r => r.Envelope.Kind == RecordKinds.Event).ShouldBe(1);
    }

    [Fact]
    public async Task PIP_U_081_What_a_partition_was_working_on_when_it_moved_arrives_at_its_next_owner()
    {
        await StartAsync();
        await GainAsync(_a, _ownsA, 3);
        var gate = new TaskCompletionSource();
        _a.Log.Broker.AckGate = gate.Task;
        var call = _a.IngestAsync([.. Enumerable.Range(0, 600).Select(i => _a.Event(_a.Door)), _a.PositionOf(_a.Door, "forced")]);
        await Eventually.UntilAsync(() => _a.Log.Broker.PublishAttempts.Count > 0, ct: Ct);

        // The first append has no answer yet; the partition goes to B, whose first write shuts A out.
        _ownsA.Lose(_p);
        _a.Log.Broker.AckGate = null;
        gate.SetResult();
        await _a.Router.OwnershipChangesApplied();
        await GainAsync(_b, _ownsB, 7);

        (await _a.PumpAsync(call, TimeSpan.FromMilliseconds(100))).Counts().ShouldBe((601, 0, 0, 0));
        _a.Records().Count.ShouldBe(601);
        _a.Records()[^1].Envelope.Kind.ShouldBe(RecordKinds.Property);
        _subscriberB.Records.Count.ShouldBe(601);
    }

    [Fact]
    public async Task PIP_U_082_At_a_stop_what_no_owner_took_is_rejected_and_counted()
    {
        await StartAsync();
        _ownsA.HeldElsewhere(_p, 2); // By a node that is gone: nobody listens.
        var call = _a.IngestAsync(_a.PositionOf(_a.Door, "open"), _a.Event(_a.Door));
        await Eventually.UntilAsync(() => !_a.Transport.Requests.IsEmpty, ct: Ct);

        var stopping = StopAsync();
        await _a.PumpAsync(stopping, TimeSpan.FromSeconds(1));

        var result = await DoneAsync(call);
        result.Rejected.Select(r => r.Error.Code.Value).ShouldBe([PipelineErrors.LogUnavailableCode, PipelineErrors.LogUnavailableCode]);
        _a.Logs.Entries.Single(e => e.EventId == 1644).RenderedMessage.ShouldContain("2 queued");
        (await DoneAsync(_a.IngestAsync(_a.Event(_a.Door)))).Rejected.Single().Error.Code.Value.ShouldBe(PipelineErrors.LogUnavailableCode);

        async Task<bool> StopAsync()
        {
            await _a.Router.StopAsync(Ct);
            return true;
        }
    }

    [Fact]
    public async Task PIP_U_083_Requests_are_bounded_and_a_connection_has_one_per_partition_at_a_time()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        var calls = Enumerable.Range(0, 30).Select(_ => _a.IngestAsync([.. Enumerable.Range(0, 60).Select(_ => _a.Event(_a.Door))])).ToList();
        foreach (var call in calls)
        {
            (await DoneAsync(call)).Accepted.ShouldBe(60);
        }

        _a.Transport.MostAtOnce.ShouldBe(1);
        _a.Transport.Requests.ShouldAllBe(r => r.Request.Items.Count <= ObservationLanes.MaxDelivery);
        _a.Transport.Requests.Sum(r => r.Request.Items.Count).ShouldBe(1800);
        _a.Transport.Requests.ShouldAllBe(r => r.Request.After == null, "nothing was sent again");
    }

    [Fact]
    public async Task PIP_U_084_A_single_node_has_no_lanes_and_opens_no_connection_for_them()
    {
        await using var single = new ServiceCollection().AddSingleton<IIngestDirectory>(_a.Directory).AddWatchpointModel().AddSingleton(new EventLogEndpoint("nats://127.0.0.1:1", null)).AddPipeline(new PipelineOptions())
            .BuildServiceProvider();
        single.GetRequiredService<IObservationIngest>().ShouldNotBeNull();
        var lifecycle = (PartitionRouter)single.GetRequiredService<IPipelineLifecycle>();
        lifecycle.BeforeStop.ShouldBeNull("no lanes were created");

        await using var node = new ServiceCollection().AddSingleton<IIngestDirectory>(_a.Directory).AddWatchpointModel().AddSingleton(new EventLogEndpoint("nats://127.0.0.1:1", null)).AddSingleton<IWorkOwnership>(_ownsA)
            .AddPipeline(new PipelineOptions()).BuildServiceProvider();
        ((PartitionRouter)node.GetRequiredService<IPipelineLifecycle>()).BeforeStop.ShouldNotBeNull("a node without connections takes the observations of the others");
    }

    [Fact]
    public async Task PIP_U_085_A_long_wait_is_logged_once_per_minute_and_its_end_too()
    {
        await StartAsync();
        var call = _a.IngestAsync(_a.PositionOf(_a.Door, "open"));
        var start = _a.Time.GetUtcNow();
        await PumpUntilAsync(() => _a.Time.GetUtcNow() - start > TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(1));

        var waiting = _a.Logs.Entries.Single(e => e.EventId == 1671).RenderedMessage;
        waiting.ShouldContain(_a.Connection.Value.ToString());
        waiting.ShouldContain("no node listens");
        await GainAsync(_a, _ownsA, 3);
        (await DoneAsync(call)).Accepted.ShouldBe(1);
        await Eventually.UntilAsync(() => _a.Logs.Entries.Count(e => e.EventId == 1672) == 1, ct: Ct);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public async Task PIP_U_086_When_an_observation_is_not_taken_those_after_it_wait_for_it(int maxBatch)
    {
        var ownership = new TestWorkOwnership();
        await using var node = new IngestHarness(o => o.MaxBatch = maxBatch, null, false, ownership);
        ownership.Gain(_p, 3);
        await node.StartAsync();
        (await DoneAsync(node.IngestAsync(node.PositionOf(node.Door, "open")))).Accepted.ShouldBe(1);

        // Another node wrote to the partition: the next write is refused and the lease given up. This node gets it back at once, so
        // that the write after it would pass.
        ownership.Changed += change =>
        {
            if (!change.Gained)
            {
                ownership.Gain(_p, 9);
            }
        };
        var other = new TestWorkOwnership();
        other.Gain(_p, 4);
        using (var writer = node.Log.OtherWriter(other))
        {
            await writer.AppendAsync([node.Log.Envelope(1, node.Door)], Ct);
        }

        Observation[] batch = [node.PositionOf(node.Door, "closed"), node.Event(node.Door), node.PositionOf(node.Door, "forced"), node.PositionOf(node.Door, "heldOpen")];
        (await node.PumpAsync(node.IngestAsync(batch), TimeSpan.FromMilliseconds(100))).Accepted.ShouldBe(4);

        ownership.FencedOut.ShouldNotBeEmpty();
        node.Records().Skip(2).Select(r => r.Envelope.Id).ShouldBe(batch.Select(o => o.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PIP_U_144_A_request_that_arrives_after_its_lane_went_on_changes_nothing(bool afterTheAnswersAreForgotten)
    {
        await StartAsync();
        _ownsA.HeldElsewhere(_p, 2);
        var way = new TaskCompletionSource();
        _a.Transport.OnTheWay = way.Task;
        var first = _a.IngestAsync(_a.PositionOf(_a.Door, "forced"));
        await Eventually.UntilAsync(() => !_a.Transport.Requests.IsEmpty, ct: Ct);

        // The partition comes to the node that sent it: that one goes on by itself.
        await GainAsync(_a, _ownsA, 3);
        (await DoneAsync(first)).Accepted.ShouldBe(1);
        (await DoneAsync(_a.IngestAsync(_a.PositionOf(_a.Door, "closed")))).Accepted.ShouldBe(1);
        _a.Log.Broker.ForgetIds();
        if (afterTheAnswersAreForgotten)
        {
            // Looked through when a partition comes or goes.
            _a.Time.Advance(TimeSpan.FromMinutes(11));
            var q = (_p + 1) % Partitioning.PartitionCount;
            _ownsA.Gain(q, 4);
            await _a.Router.OwnershipChangesApplied();
            await Eventually.UntilAsync(() => _a.Transport.Listens(q), ct: Ct);
        }

        way.SetResult();
        await Eventually.UntilAsync(() => _a.Transport.Answer is not null, ct: Ct);

        ForwardedObservations.ReadAnswer(await _a.Transport.Answer!).Here.ShouldBeFalse("refused");
        Positions().ShouldBe(["forced", "closed"]);
    }

    [Fact]
    public async Task PIP_U_145_A_request_that_waited_at_a_node_while_the_partition_left_and_came_back_changes_nothing()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 3);
        var node = new TaskCompletionSource();
        _a.Transport.AtTheNode = node.Task;
        var first = _a.IngestAsync(_a.PositionOf(_a.Door, "forced"));
        await Eventually.UntilAsync(() => _a.Transport.MostAtOnce == 1, ct: Ct);

        // B stands still with the request; the lane goes on at A, and then the partition is at B again.
        _ownsB.Lose(_p);
        await _b.Router.OwnershipChangesApplied();
        await GainAsync(_a, _ownsA, 5);
        (await DoneAsync(first)).Accepted.ShouldBe(1);
        (await DoneAsync(_a.IngestAsync(_a.PositionOf(_a.Door, "closed")))).Accepted.ShouldBe(1);
        _ownsA.Lose(_p);
        await _a.Router.OwnershipChangesApplied();
        await GainAsync(_b, _ownsB, 7);
        _b.Router.RunningWorker(_p).ShouldNotBeNull();
        _a.Log.Broker.ForgetIds();

        _a.Transport.AtTheNode = null;
        node.SetResult();
        await Eventually.UntilAsync(() => _a.Transport.Answer is not null, ct: Ct);

        ForwardedObservations.ReadAnswer(await _a.Transport.Answer!).Here.ShouldBeFalse("refused");
        Positions().ShouldBe(["forced", "closed"]);
        (await DoneAsync(_a.IngestAsync(_a.PositionOf(_a.Door, "open")))).Accepted.ShouldBe(1);
        Positions().ShouldBe(["forced", "closed", "open"]);
    }

    [Fact]
    public async Task PIP_U_146_A_request_that_the_network_held_back_until_the_partition_had_moved_on_changes_nothing()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 3);
        var way = new TaskCompletionSource();
        _a.Transport.OnTheWay = way.Task;
        var first = _a.IngestAsync(_a.PositionOf(_a.Door, "forced"));
        await Eventually.UntilAsync(() => !_a.Transport.Requests.IsEmpty, ct: Ct);

        // The lane goes on at A, and the partition is at B again before the request leaves the network: B never heard of the lane.
        _ownsB.Lose(_p);
        await _b.Router.OwnershipChangesApplied();
        await GainAsync(_a, _ownsA, 5);
        (await DoneAsync(first)).Accepted.ShouldBe(1);
        (await DoneAsync(_a.IngestAsync(_a.PositionOf(_a.Door, "closed")))).Accepted.ShouldBe(1);
        _ownsA.Lose(_p);
        await _a.Router.OwnershipChangesApplied();
        await Eventually.UntilAsync(() => !_a.Transport.Listens(_p), ct: Ct);
        await GainAsync(_b, _ownsB, 7);
        _a.Log.Broker.ForgetIds();

        _a.Transport.OnTheWay = null;
        way.SetResult();
        await Eventually.UntilAsync(() => _a.Transport.Answer is not null, ct: Ct);

        ForwardedObservations.ReadAnswer(await _a.Transport.Answer!).Here.ShouldBeFalse("refused");
        Positions().ShouldBe(["forced", "closed"]);
        (await DoneAsync(_a.IngestAsync(_a.PositionOf(_a.Door, "open")))).Accepted.ShouldBe(1);
        Positions().ShouldBe(["forced", "closed", "open"]);
    }

    private Task<IngestResult> DoneAsync(Task<IngestResult> call) => _a.PumpAsync(call, TimeSpan.FromMilliseconds(100));

    /// <summary>Lets the time pass, one step per look, until the condition holds: a request that came too early is sent again.</summary>
    private Task PumpUntilAsync(Func<bool> condition, TimeSpan? step = null) => Eventually.UntilAsync(
        () =>
        {
            _a.Time.Advance(step ?? TimeSpan.FromMilliseconds(100));
            return condition();
        },
        ct: Ct);

    /// <summary>One node runs the connection; the other one knows its token.</summary>
    private void Connected(TestWorkOwnership node, TestWorkOwnership other, ulong token)
    {
        node.Gain(_a.Connection, token);
        other.HeldElsewhere(_a.Connection, token);
    }

    private async Task StartAsync()
    {
        await _a.StartAsync();
        await _b.StartAsync();
    }

    private async Task GainAsync(IngestHarness node, TestWorkOwnership ownership, ulong token)
    {
        ownership.Gain(_p, token);
        (ownership == _ownsA ? _ownsB : _ownsA).HeldElsewhere(_p, token);
        await node.Router.OwnershipChangesApplied();
        await Eventually.UntilAsync(() => _a.Transport.Listens(_p), ct: Ct);
    }

    private IEnumerable<string> Positions() => _a.Records()
        .Where(r => r.Envelope.Kind == RecordKinds.Property)
        .Select(r => _a.PropertyBody(r))
        .Where(b => b.Path == IngestHarness.Position.Value)
        .Select(b => b.Value.ToString()!.Replace("enum:", string.Empty, StringComparison.Ordinal));
}
