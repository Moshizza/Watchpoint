using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Host.Nats;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Hosting.Tests;

[Trait("layer", "U")]
[Trait("spec", "HST")]
public sealed class EventLogWritingWatchTests : IDisposable
{
    private const string Full = "JetStream stream '$G > WP_LOG' write error: write /data/8.blk: no space left on device";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly LogCollector _logs = new();
    private readonly FakeEventLogDisk _disk = new() { HasMargin = true };
    private readonly Writes _writes = new();
    private readonly Journal _journal = new();
    private readonly Screens _screens = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _logs.Dispose();

    [Fact]
    public async Task HST_U_072_Every_screen_says_at_once_that_nothing_is_recorded()
    {
        using var guard = new EventLogDiskGuard(_disk, _time, NullLogger<EventLogDiskGuard>.Instance);
        using var one = Watch(guard);
        one.Show();
        one.Sample.Stop.ShouldBe(EventLogStop.None);

        // Full, without a margin: the server waits for room.
        (_disk.HasMargin, _disk.Free, _disk.Error) = (false, 5 << 20, Full);
        await guard.LookAsync(Ct);
        one.Show();
        one.Show();
        _screens.Alerts.ShouldBe(["eventLogFull"], "once");
        var sample = one.Sample;
        (sample.Stop, sample.Since, sample.Alone, sample.FreeBytes, sample.MarginMissing).ShouldBe((EventLogStop.DiskFull, _time.GetUtcNow(), true, 5 << 20, true));

        _disk.Error = null;
        await guard.LookAsync(Ct);
        one.Show();
        _screens.Alerts.ShouldBe(["eventLogFull", null]);

        // One full disk of several: the others take the records, only the health of the node says it.
        _screens.Alerts.Clear();
        _disk.Error = Full;
        await guard.LookAsync(Ct);
        using var member = Watch(guard, new Members(2));
        member.Show();
        _screens.Alerts.ShouldBeEmpty();
        (member.Sample.Stop, member.Sample.Alone).ShouldBe((EventLogStop.DiskFull, false));
        _writes.Refused = [new StreamRefusal("WP_LOG", _time.GetUtcNow())];
        member.Show();
        _screens.Alerts.ShouldBe(["eventLogFull"], "now the others do not take them either");
        member.Sample.Alone.ShouldBeTrue("health does not say that the others go on");
    }

    [Theory]
    [InlineData(null, 1, true)]
    [InlineData(null, 3, true)]
    [InlineData(Full, 1, false)]
    [InlineData(Full, 3, true)]
    [InlineData("JetStream stream '$G > WP_LOG' write error: input/output error", 1, false)]
    [InlineData("JetStream stream '$G > WP_LOG' write error: input/output error", 3, true)]
    public async Task HST_U_075_Whenever_the_screens_say_it_health_says_why(string? words, int members, bool refuses)
    {
        using var guard = new EventLogDiskGuard(_disk, _time, NullLogger<EventLogDiskGuard>.Instance);
        _disk.Turn = false;
        _disk.Error = words;
        await guard.LookAsync(Ct);
        _writes.Refused = refuses ? [new StreamRefusal("WP_LOG", _time.GetUtcNow().AddMinutes(-1))] : [];
        using var own = Watch(guard, new Members(members));
        own.Show();

        _screens.Alerts.ShouldHaveSingleItem().ShouldNotBeNull();
        own.Sample.Stop.ShouldNotBe(EventLogStop.None);
        own.Sample.Stop.ShouldNotBe(EventLogStop.ForeignServer, "that one is restarted by hand");
        if (words is null)
        {
            (own.Sample.Stop, own.Sample.Words, own.Sample.Since).ShouldBe((EventLogStop.NotTaken, "WP_LOG", _time.GetUtcNow().AddMinutes(-1)));
        }
    }

    [Fact]
    public async Task HST_U_076_A_stream_that_refuses_before_the_guard_has_looked_names_the_full_disk()
    {
        using var guard = new EventLogDiskGuard(_disk, _time, NullLogger<EventLogDiskGuard>.Instance);
        using var watch = Watch(guard);
        await guard.LookAsync(Ct);

        // The guard looks every ten seconds; a stream refuses before that.
        (_disk.HasMargin, _disk.Free, _disk.Error) = (false, 5 << 20, Full);
        _writes.Refused = [new StreamRefusal("WP_LOG", _time.GetUtcNow())];
        watch.Show();
        var sample = watch.Sample;
        (sample.Stop, sample.Since, sample.FreeBytes).ShouldBe((EventLogStop.DiskFull, _time.GetUtcNow(), 5 << 20));

        await guard.LookAsync(Ct);
        watch.Show();
        watch.Sample.Stop.ShouldBe(EventLogStop.DiskFull);
        _screens.Alerts.ShouldBe(["eventLogFull"], "the same cause from the first moment");
    }

    [Fact]
    public async Task HST_U_077_After_a_restart_on_the_room_of_the_margin_the_disk_is_still_the_cause()
    {
        using var guard = new EventLogDiskGuard(_disk, _time, NullLogger<EventLogDiskGuard>.Instance);
        using var watch = Watch(guard);
        var began = _time.GetUtcNow();
        _writes.Refused = [new StreamRefusal("WP_LOG", began)];
        (_disk.Free, _disk.Error) = (0, Full);
        _disk.OnRestart = () => _disk.Error = null;
        await guard.LookAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(10));
        await guard.LookAsync(Ct);
        guard.Problem.ShouldBeNull("the server writes again, on the room of the margin");

        // The stream was not asked since: nobody made room.
        watch.Show();
        (watch.Sample.Stop, watch.Sample.Since).ShouldBe((EventLogStop.DiskFull, began));
        _screens.Alerts.ShouldBe(["eventLogFull"]);

        // One that refuses only since the server writes again has another reason.
        _writes.Refused = [new StreamRefusal("WP_LOG", _time.GetUtcNow().AddSeconds(1))];
        watch.Sample.Stop.ShouldBe(EventLogStop.NotTaken);

        // Room again, and the stream still refuses: it is not the disk.
        _writes.Refused = [new StreamRefusal("WP_LOG", began)];
        _disk.Free = 100_000L << 20;
        await guard.LookAsync(Ct);
        watch.Show();
        watch.Sample.Stop.ShouldBe(EventLogStop.NotTaken);
        _screens.Alerts.ShouldBe(["eventLogFull", "eventLogNotWriting"]);
    }

    [Fact]
    public void HST_U_073_A_server_of_the_customer_that_takes_nothing_and_a_drained_node()
    {
        var place = new Place { IsDrainedAlone = true };
        using var watch = Watch(null, null, place);
        watch.Show();
        _writes.Refused = [new StreamRefusal("WP_CFG", _time.GetUtcNow()), new StreamRefusal("WP_LOG", _time.GetUtcNow().AddMinutes(-1))];
        watch.Show();
        _screens.Alerts.ShouldBe(["drainedAlone", "eventLogNotWriting"], "the log goes first");
        (watch.Sample.Stop, watch.Sample.Since, watch.Sample.Words).ShouldBe((EventLogStop.ForeignServer, _time.GetUtcNow().AddMinutes(-1), "WP_CFG, WP_LOG"));

        _writes.Refused = [];
        watch.Show();
        _screens.Alerts[^1].ShouldBe("drainedAlone");
    }

    [Fact]
    public async Task HST_U_074_The_journal_gets_what_was_not_recorded_once()
    {
        using var watch = Watch(null);
        await watch.TellAsync(Ct);
        _journal.Tried.ShouldBeEmpty();

        var lost = new UnrecordedObservations(Guid.NewGuid(), 42, _time.GetUtcNow(), _time.GetUtcNow().AddMinutes(3));
        _writes.Unrecorded = lost;
        _journal.Fails = true;
        await watch.TellAsync(Ct);
        _writes.Unrecorded.ShouldNotBeNull();
        watch.Sample.NotRecorded.ShouldBe(42);

        _journal.Fails = false;
        await watch.TellAsync(Ct);
        await watch.TellAsync(Ct);
        _journal.Tried.Select(t => (t.Id, t.Kind)).ShouldBe([(lost.Id, "eventLog.notRecorded"), (lost.Id, "eventLog.notRecorded")], "the same record until the log has it");
        _journal.Tried[^1].Payload["count"].ShouldBe(WpValue.Int(42));
        _journal.Tried[^1].Payload["to"].ShouldBe(WpValue.String("2026-01-01T00:03:00.0000000+00:00"));
        watch.Sample.NotRecorded.ShouldBe(0);
        _logs.WithEventId(1183).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task HST_U_094_The_line_does_not_wait_for_the_journal()
    {
        using var watch = Watch(null);
        _writes.Unrecorded = new UnrecordedObservations(Guid.NewGuid(), 1, _time.GetUtcNow(), _time.GetUtcNow());
        _journal.Waits = new TaskCompletionSource();
        await watch.StartAsync(Ct);
        await UntilAsync(() => _journal.Tried.Count == 1);

        // The log goes away again while it is told.
        _writes.Refused = [new StreamRefusal("WP_LOG", _time.GetUtcNow())];
        await UntilAsync(() => _screens.Alerts.Contains("eventLogNotWriting"));
        _journal.Tried.Count.ShouldBe(1, "one at a time");
        _journal.Waits.SetResult();
        await UntilAsync(() => _writes.Unrecorded is null);
        await watch.StopAsync(Ct);

        Task UntilAsync(Func<bool> condition) => Eventually.UntilAsync(
            () =>
            {
                _time.Advance(TimeSpan.FromSeconds(1));
                return condition();
            },
            ct: Ct);
    }

    private EventLogWritingWatch Watch(EventLogDiskGuard? guard, IClusterMembership? members = null, IPlacementStatus? place = null) =>
        new(new NodeSettings(), _writes, _journal, _screens, _time, LoggerFactory.Create(b => b.AddProvider(_logs)).CreateLogger<EventLogWritingWatch>(), guard, place, members);

    private sealed class Writes : IEventLogWriteStatus
    {
        public IReadOnlyList<StreamRefusal> Refused { get; set; } = [];

        public UnrecordedObservations? Unrecorded { get; set; }

        public UnrecordedObservations? ToTell() => Unrecorded;

        public void Told(Guid id) => Unrecorded = Unrecorded?.Id == id ? null : Unrecorded;
    }

    private sealed class Journal : ISystemEventPublisher
    {
        public bool Fails { get; set; }

        public TaskCompletionSource? Waits { get; set; }

        public List<(Guid Id, string Kind, IReadOnlyDictionary<string, WpValue> Payload)> Tried { get; } = [];

        public ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct) =>
            throw new InvalidOperationException("An id of its own would be stored twice.");

        public ValueTask PublishAsync(Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
        {
            Tried.Add((eventId, kind, payload));
            return Fails ? throw new PipelineException(PipelineErrors.LogUnavailable("full")) : Waits is { } waits ? new ValueTask(waits.Task) : ValueTask.CompletedTask;
        }
    }

    private sealed class Screens : ILiveSystemPublisher
    {
        public List<string?> Alerts { get; } = [];

        public void PublishNotice(NoticeMessage notice)
        {
        }

        public void SetMaintenance(bool active)
        {
        }

        public void SetLicenceBanner(string? banner, DateTimeOffset? until = null, PermissionCode? only = null)
        {
        }

        public void SetClusterAlert(string? alert) => Alerts.Add(alert);
    }

    private sealed class Place : IPlacementStatus
    {
        public event Action? Changed
        {
            add { }
            remove { }
        }

        public IReadOnlyList<PinStatus> Pins => [];

        public bool IsDrained => IsDrainedAlone;

        public bool IsDrainedAlone { get; init; }
    }

    private sealed class Members(int count) : IClusterMembership
    {
        public event Action<MembershipChange>? Changed
        {
            add { }
            remove { }
        }

        public event Action<bool>? QuorumChanged
        {
            add { }
            remove { }
        }

        public NodeId Self => NodeId.New();

        public bool HasQuorum => true;

        IReadOnlyList<NodeInfo> IClusterMembership.Members => new NodeInfo[count];
    }
}
