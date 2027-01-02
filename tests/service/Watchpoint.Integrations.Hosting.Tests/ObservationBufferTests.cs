using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.IntegrationHost.Context;
using Watchpoint.IntegrationHost.Remote;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Kernel.Testing;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>The remote host's durable observation buffer (IHO §10).</summary>
[Trait("layer", "U")]
[Trait("spec", "IHO")]
public sealed class ObservationBufferTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wp-buffer-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)));
    private readonly FakeTimeProvider _time = TestTime.CreateProvider();

    private string DbPath => Path.Combine(_folder, "buffer.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void IHO_U_041_Buffer_writes_before_send_and_deletes_on_ack()
    {
        long last;
        using (var buffer = new ObservationBuffer(DbPath, BufferLimits.Default, _time))
        {
            last = buffer.Append([("c1", Property("d1", "a.b", 1)), ("c1", Event("d1", "a.e")), ("c2", Property("d2", "a.b", 2, sourceUs: 42))], offline: false);
            last.ShouldBe(3);
            buffer.Count.ShouldBe(3);
        }

        // Durable: a new instance (host restart) reads what was written, in order.
        using (var buffer = new ObservationBuffer(DbPath, BufferLimits.Default, _time))
        {
            var read = buffer.Read(0, 10);
            read.Select(r => (r.Seq, r.ConnectionId)).ShouldBe([(1L, "c1"), (2L, "c1"), (3L, "c2")]);

            // A report without a source time keeps the buffered time; one with a source time keeps it.
            var bufferedUs = _time.GetUtcNow().ToUnixTimeMilliseconds() * 1000;
            read[0].Item.Property.SourceTimeUs.ShouldBe(bufferedUs);
            read[1].Item.Event.SourceTimeUs.ShouldBe(bufferedUs);
            read[2].Item.Property.SourceTimeUs.ShouldBe(42);
            buffer.Read(1, 1).Single().Seq.ShouldBe(2);
            buffer.Read(0, 10, ["c2"]).Single().Seq.ShouldBe(3);
            buffer.Connections().Order(StringComparer.Ordinal).ShouldBe(["c1", "c2"]);

            // Acknowledged observations are deleted; numbering continues after a restart.
            buffer.Delete([1, 2]);
            buffer.Count.ShouldBe(1);
            buffer.FirstSeq().ShouldBe(3);
            buffer.Append([("c1", Property("d1", "a.b", 3))], offline: true).ShouldBe(4);
            buffer.Read(3, 10).Single().Offline.ShouldBeTrue();
            buffer.Delete([3, 4]);
            buffer.Count.ShouldBe(0);
            buffer.Bytes.ShouldBe(0);
            buffer.FirstSeq().ShouldBe(long.MaxValue);
        }
    }

    [Fact]
    public void IHO_U_077_Store_writes_wait_behind_their_observations_and_survive_a_restart()
    {
        using (var buffer = new ObservationBuffer(DbPath, BufferLimits.Default, _time))
        {
            buffer.Append([("c1", Event("d1", "a.e")), ("c2", Event("d2", "a.e"))], offline: true);
            buffer.TryKeepStoreWrite("c1", new StoreWrite("cursor", [1], [[]])).ShouldBeTrue();
            buffer.Append([("c1", Event("d1", "a.e"))], offline: true);
            buffer.TryKeepStoreWrite("c1", new StoreWrite("cursor", [2], [[], [7]])).ShouldBeTrue();
            buffer.TryKeepStoreWrite("c2", new StoreWrite("gone", null, [[8]])).ShouldBeTrue();

            // Bounded as the node's store is: 64 KB for a value, 1 MB for a connection.
            buffer.TryKeepStoreWrite("c1", new StoreWrite("big", new byte[(64 * 1024) + 1], [[]])).ShouldBeFalse();
            Enumerable.Range(0, 17).Count(i => buffer.TryKeepStoreWrite("c3", new StoreWrite("k" + i, new byte[64 * 1024], [[]]))).ShouldBe(15);
        }

        using (var buffer = new ObservationBuffer(DbPath, BufferLimits.Default, _time))
        {
            var last = buffer.StoreWrite("c1", "cursor")!;
            last.Value.ShouldBe([2], "the last one counts");
            last.Known.ShouldBe([[]]);
            buffer.StoreWrite("c2", "gone")!.Value.ShouldBeNull();

            // Each connection waits for its own observations. The first write does not wait for those reported after it.
            buffer.ConfirmedStoreWrites("c1").ShouldBeEmpty();
            buffer.Delete([1]);
            buffer.ConfirmedStoreWrites("c1").ShouldHaveSingleItem().Value.ShouldBe([1]);
            buffer.StoreWriteTaken("c1", "cursor", [7]);
            buffer.ConfirmedStoreWrites("c1").ShouldBeEmpty();
            buffer.StoreWrite("c1", "cursor")!.Known.ShouldBe([[7]]);
            buffer.Delete([3]);
            buffer.ConfirmedStoreWrites("c1").ShouldHaveSingleItem().Value.ShouldBe([2]);
            buffer.ConfirmedStoreWrites("c2").ShouldBeEmpty();
            buffer.Delete([2]);
        }

        using (var buffer = new ObservationBuffer(DbPath, BufferLimits.Default, _time))
        {
            // The numbers go on after the ones the writes know, though no observation is left.
            buffer.Append([("c1", Event("d1", "a.e"))], offline: true).ShouldBe(4);
            buffer.ConfirmedStoreWrites("c1").ShouldHaveSingleItem();

            // Events of c1 are dropped: its cursor must not hide them. The others are not touched.
            buffer.Limits = new BufferLimits(1, TimeSpan.FromDays(7));
            buffer.Append([("c1", Event("d1", "a.e"))], offline: true);
            buffer.StoreWrite("c1", "cursor").ShouldBeNull();
            buffer.TryKeepStoreWrite("c1", new StoreWrite("cursor", [3], [[]])).ShouldBeTrue();
            buffer.StoreWrite("c1", "cursor").ShouldBeNull();
            buffer.StoreWrite("c2", "gone").ShouldNotBeNull();

            // Nobody came for the others within the age limit of the observations.
            _time.Advance(TimeSpan.FromDays(8));
            buffer.Append([("c1", Property("d1", "a.b", 1))], offline: true);
            buffer.HasStoreWrites.ShouldBeFalse();
        }
    }

    [Fact]
    public void IHO_U_042_Buffer_limits_coalesce_properties_drop_old_events_and_count()
    {
        var itemBytes = Property("d1", "a.b", 0).CalculateSize() + ObservationBuffer.RowOverhead;
        using var buffer = new ObservationBuffer(DbPath, new BufferLimits(itemBytes * 100, TimeSpan.FromDays(7)), _time);

        // Within the limit: nothing coalesced.
        buffer.Append([.. Enumerable.Range(0, 50).Select(i => ("c1", Property("d1", "a.b", i)))], offline: true);
        buffer.Count.ShouldBe(50);
        buffer.Dropped.ShouldBe(0);

        // Beyond it: the latest value per (connection, device, path) is kept, older ones are dropped and counted.
        buffer.Append([.. Enumerable.Range(50, 60).Select(i => ("c1", Property("d1", "a.b", i))), ("c1", Property("d2", "a.b", 7)), ("c2", Property("d1", "a.b", 8))], offline: true);
        var left = buffer.Read(0, 1000);
        left.Count.ShouldBe(3);
        left.Single(r => r.ConnectionId == "c1" && r.Item.Property.Device.NativeId == "d1").Item.Property.Value.IntValue.ShouldBe(109);
        buffer.Dropped.ShouldBe(109);

        // Events are kept while within the limit, and dropped beyond the age limit.
        buffer.Append([.. Enumerable.Range(0, 20).Select(i => ("c1", Event("d1", "a.e")))], offline: true);
        buffer.Count.ShouldBe(23);
        _time.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        buffer.Append([("c1", Event("d1", "a.e"))], offline: true);
        buffer.Read(0, 1000).Count(r => r.Item.BodyCase == Observation.BodyOneofCase.Event).ShouldBe(1);
        buffer.Count.ShouldBe(4);

        // Events beyond the size limit: oldest first, until 90 % of the limit.
        buffer.Append([.. Enumerable.Range(0, 150).Select(i => ("c1", Event("d1", "a.e", i)))], offline: true);
        buffer.Bytes.ShouldBeLessThanOrEqualTo(itemBytes * 100);
        var events = buffer.Read(0, 1000).Where(r => r.Item.BodyCase == Observation.BodyOneofCase.Event).ToList();
        events[^1].Item.Event.Payload.Entries["n"].IntValue.ShouldBe(149);
        events.Select(e => e.Seq).ShouldBeInOrder();
        buffer.Read(0, 1000).Count(r => r.Item.BodyCase == Observation.BodyOneofCase.Property).ShouldBe(3);

        // The counter survives a restart until it is reported.
        var dropped = buffer.Dropped;
        dropped.ShouldBeGreaterThan(109 + 20);
        buffer.Dispose();
        using var reopened = new ObservationBuffer(DbPath, BufferLimits.Default, _time);
        reopened.TakeDropped().ShouldBe(dropped);
        reopened.Dropped.ShouldBe(0);
    }

    [Fact]
    public async Task IHO_U_043_Flush_completes_on_acknowledgement_online_and_on_local_durability_offline()
    {
        var ct = TestContext.Current.CancellationToken;
        using var buffer = new ObservationBuffer(DbPath, BufferLimits.Default, _time);
        var instances = new Dictionary<string, string>(StringComparer.Ordinal) { ["i1"] = "c1" };
        var sent = new List<ObservationBatch>();
        var batcher = new ObservationBatcher(m => sent.Add(m.Observations), maxBatchItems: 500, maxBuffered: 100,
            new ObservationDurability(buffer, i => instances.GetValueOrDefault(i), c => instances.FirstOrDefault(p => p.Value == c).Key,
                () => [.. instances.Values]));

        // Offline from the start (no session yet): reports are written to the buffer, a flush completes once they are durable.
        for (var i = 0; i < 1200; i++)
        {
            batcher.Enqueue(Property("d1", "a.b", i));
        }

        batcher.Enqueue(new Observation { InstanceId = "unknown", Property = Property("d1", "a.b", 0).Property });
        (await batcher.FlushAsync("i1", ct)).ShouldBe(new Integration.Abstractions.Context.SinkFlushResult(0, 0, 0));
        buffer.Count.ShouldBe(1200);
        sent.ShouldBeEmpty();

        // Online: the buffer is replayed in order, one batch in flight, flagged replayed; acknowledged rows are deleted.
        var flushed = batcher.WaitAcknowledgedAsync(ct);
        batcher.SetOnline(true);
        sent.Count.ShouldBe(1);
        sent[0].Items.Count.ShouldBe(500);
        sent[0].Items.ShouldAllBe(o => o.Replayed && o.InstanceId == "i1");
        sent[0].Items.Select(o => o.Property.Value.IntValue).ShouldBe(Enumerable.Range(0, 500).Select(i => (long)i));
        flushed.IsCompleted.ShouldBeTrue("the flush was satisfied offline by durability");
        batcher.OnAck(new ObservationAck { Batch = sent[0].Batch });
        buffer.Count.ShouldBe(700);
        batcher.OnAck(new ObservationAck { Batch = sent[1].Batch });
        batcher.OnAck(new ObservationAck { Batch = sent[2].Batch });
        buffer.Count.ShouldBe(0);
        sent.Sum(b => b.Items.Count).ShouldBe(1200);

        // Online reports are written before they are sent and not flagged; a flush waits for the acknowledgement.
        batcher.Enqueue(Property("d1", "a.b", 9));
        buffer.Count.ShouldBe(1);
        sent[^1].Items.Single().Replayed.ShouldBeFalse();
        batcher.Enqueue(Property("d1", "a.b", 10));
        var flush = batcher.FlushAsync("i1", ct).AsTask();
        flush.IsCompleted.ShouldBeFalse();
        batcher.OnAck(new ObservationAck { Batch = sent[^1].Batch, Counts = { new SinkCounts { InstanceId = "i1", Accepted = 1 } } });
        flush.IsCompleted.ShouldBeFalse();
        batcher.OnAck(new ObservationAck { Batch = sent[^1].Batch, Counts = { new SinkCounts { InstanceId = "i1", Accepted = 1 } } });
        (await flush).Accepted.ShouldBe(2);

        // The link drops with a batch in flight: a flush completes on durability; the batch stays buffered and is sent again
        // after a new session, with the connection's new instance.
        batcher.Enqueue(Property("d1", "a.b", 11));
        var waiting = batcher.FlushAsync("i1", ct).AsTask();
        batcher.SetOnline(false);
        await waiting;
        buffer.Count.ShouldBe(1);
        batcher.Reset();
        instances.Clear();
        batcher.SetOnline(true);
        sent[^1].Items.Single().Property.Value.IntValue.ShouldBe(11);
        sent[^1].Items.Single().Replayed.ShouldBeTrue("reported online but unacknowledged when the loss was noticed: it arrives late");
        var resent = sent.Count;
        batcher.Reset();
        batcher.SetOnline(false);
        batcher.SetOnline(true);
        sent.Count.ShouldBe(resent, "a connection without an instance in this session waits");
        instances["i2"] = "c1";
        batcher.Enqueue(new Observation { InstanceId = "i2", Property = Property("d1", "a.b", 12).Property });
        sent[^1].Items.Select(o => (o.InstanceId, o.Property.Value.IntValue)).ShouldBe([("i2", 11L), ("i2", 12L)]);
    }

    [Fact]
    public async Task IHO_U_054_Rows_the_node_holds_stay_buffered_until_settled_and_go_to_the_next_instance_with_the_same_id()
    {
        var ct = TestContext.Current.CancellationToken;
        using var buffer = new ObservationBuffer(DbPath, BufferLimits.Default, _time);
        var instances = new Dictionary<string, string>(StringComparer.Ordinal) { ["i1"] = "c1" };
        var sent = new List<ObservationBatch>();
        using var batcher = new ObservationBatcher(m => sent.Add(m.Observations), maxBatchItems: 500, maxBuffered: 100,
            new ObservationDurability(buffer, i => instances.GetValueOrDefault(i), c => instances.FirstOrDefault(p => p.Value == c).Key,
                () => [.. instances.Values]), _time);
        batcher.Enqueue(Event("new", "a.held", 1));
        batcher.Enqueue(Event("known", "a.b", 2));
        batcher.Enqueue(Event("new2", "a.held", 3));
        batcher.SetOnline(true);
        sent.Single().Items.Count.ShouldBe(3);
        var ids = sent[0].Items.Select(i => i.Id).ToArray();
        ids.Distinct().Count().ShouldBe(3);

        batcher.OnAck(new ObservationAck { Batch = 1, Held = { 0, 2 } });
        buffer.Count.ShouldBe(2, "the node could still lose the two it holds");
        await batcher.FlushAsync("i1", [new("srv", "new")], ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Later reports go on, and the held rows are not sent again meanwhile, not even after a resumed link.
        batcher.Enqueue(Event("known", "a.b", 4));
        sent[^1].Items.Single().Event.Path.ShouldBe("a.b");
        batcher.OnAck(new ObservationAck { Batch = 2 });
        batcher.SetOnline(false);
        batcher.SetOnline(true);
        batcher.Resend();
        sent.Count.ShouldBe(2);

        batcher.OnSettled(new ObservationSettled { Batch = 1, Items = { 2 } });
        buffer.Count.ShouldBe(1);

        // The connection stops within the hold: its next instance gets the row again, under the same id.
        instances.Clear();
        instances["i2"] = "c1";
        batcher.Enqueue(new Observation { InstanceId = "i2", Event = Event("known", "a.b", 5).Event });
        sent[^1].Items.Select(i => (i.InstanceId, i.Event.Path)).ShouldBe([("i2", "a.held"), ("i2", "a.b")]);
        sent[^1].Items[0].Id.ShouldBe(ids[0]);
        batcher.OnSettled(new ObservationSettled { Batch = 1, Items = { 0 } });
        buffer.Count.ShouldBe(2, "a settlement of before is ignored");

        // The node restarts while it holds them again.
        batcher.OnAck(new ObservationAck { Batch = sent[^1].Batch, Held = { 0 } });
        batcher.SetOnline(false);
        batcher.Reset();
        batcher.SetOnline(true);
        sent[^1].Items.Single().Id.ShouldBe(ids[0]);
        batcher.OnAck(new ObservationAck { Batch = sent[^1].Batch });
        buffer.Count.ShouldBe(0);
    }

    [Fact]
    public void IHO_U_092_What_is_reported_while_the_link_is_down_is_durable_at_once_and_late_when_it_is_back()
    {
        using var buffer = new ObservationBuffer(DbPath, BufferLimits.Default, _time);
        var sent = new List<ObservationBatch>();
        using var batcher = new ObservationBatcher(m => sent.Add(m.Observations), maxBatchItems: 500, maxBuffered: 100,
            new ObservationDurability(buffer, _ => "c1", _ => "i1", () => ["c1"]), _time);
        batcher.SetOnline(true);
        batcher.SetOnline(false);

        // Nobody flushes: a connector that only hears events (a trap) does not do it after each.
        batcher.Enqueue(Event("d1", "a.b", 1));
        buffer.Count.ShouldBe(1, "a host that stops now has not lost it");
        batcher.Enqueue(Event("d1", "a.b", 2));
        batcher.SetOnline(true);

        sent.Single().Items.Count.ShouldBe(2);
        sent.Single().Items.ShouldAllBe(o => o.Replayed);
    }

    [Fact]
    public void IHO_U_055_Held_rows_count_towards_the_buffer_limit_and_are_dropped_as_the_oldest()
    {
        var limits = new BufferLimits(20_000, TimeSpan.FromDays(7));
        using var buffer = new ObservationBuffer(DbPath, limits, _time);
        var sent = new List<ObservationBatch>();
        using var batcher = new ObservationBatcher(m => sent.Add(m.Observations), maxBatchItems: 500, maxBuffered: 100,
            new ObservationDurability(buffer, _ => "c1", _ => "i1", () => ["c1"]), _time);
        batcher.SetOnline(true);
        batcher.Enqueue(Event("new", "a.held", 0));
        batcher.OnAck(new ObservationAck { Batch = 1, Held = { 0 } });
        buffer.Count.ShouldBe(1);
        buffer.Bytes.ShouldBeGreaterThan(0);

        batcher.SetOnline(false);
        for (var i = 0; i < 1000; i++)
        {
            batcher.Enqueue(Event("known", "a.b", i));
        }

        batcher.Persist();
        buffer.Bytes.ShouldBeLessThanOrEqualTo(20_000);
        buffer.Read(0, 1000).ShouldAllBe(r => r.Item.Event.Path == "a.b", "the oldest go first, held or not");
        batcher.OnSettled(new ObservationSettled { Batch = 1, Items = { 0 } });
    }

    [Fact]
    public void IHO_U_044_Buffer_holds_reports_only_never_a_secret()
    {
        // The secret bridge hands values to the connector in memory (IHO §5.3); only what the connector reports reaches the
        // buffer. A connector that read a secret and reported device values: the secret is nowhere in the host's data folder.
        const string Secret = "S3cr3t-Pa55word-For-Device";
        using (var buffer = new ObservationBuffer(DbPath, BufferLimits.Default, _time))
        {
            buffer.Append([.. Enumerable.Range(0, 100).Select(i => ("c1", Property("d1", "a.b", i)))], offline: true);
            buffer.Append([("c1", Event("d1", "a.e"))], offline: true);
        }

        var needle = Encoding.UTF8.GetBytes(Secret);
        foreach (var file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories))
        {
            File.ReadAllBytes(file).AsSpan().IndexOf(needle).ShouldBe(-1, file);
        }
    }

    [Fact]
    public void IHO_U_045_Replay_is_in_order_at_most_20000_per_second_with_source_times_kept_and_offline_reports_flagged()
    {
        using var buffer = new ObservationBuffer(DbPath, BufferLimits.Default, _time);
        var instances = new Dictionary<string, string>(StringComparer.Ordinal) { ["i1"] = "c1" };
        var sent = new List<ObservationBatch>();
        using var batcher = new ObservationBatcher(m => sent.Add(m.Observations), maxBatchItems: 500, maxBuffered: 100,
            new ObservationDurability(buffer, i => instances.GetValueOrDefault(i), c => instances.FirstOrDefault(p => p.Value == c).Key,
                () => [.. instances.Values]), _time);

        // 45,000 events while the link is down, over three minutes; the connector gave a source time to the last one only.
        var start = _time.GetUtcNow();
        for (var i = 0; i < 45_000; i++)
        {
            if (i is 15_000 or 30_000)
            {
                batcher.Persist();
                _time.Advance(TimeSpan.FromMinutes(1));
            }

            batcher.Enqueue(Event("d1", "door.forced", i));
        }

        var given = Event("d1", "door.forced", 45_000);
        given.Event.SourceTimeUs = Watchpoint.Kernel.Protobuf.WpValueProto.ToMicroseconds(start.AddHours(-1));
        batcher.Enqueue(given);
        batcher.Persist();

        // The node acknowledges every batch at once: what leaves within a second is bounded by the rate, not by the node.
        var acked = 0;
        void Acknowledge()
        {
            while (acked < sent.Count)
            {
                batcher.OnAck(new ObservationAck { Batch = sent[acked++].Batch });
            }
        }

        batcher.SetOnline(true);
        Acknowledge();
        sent.Sum(b => b.Items.Count).ShouldBe(20_000);
        _time.Advance(TimeSpan.FromMilliseconds(999));
        Acknowledge();
        sent.Sum(b => b.Items.Count).ShouldBe(20_000);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Acknowledge();
        sent.Sum(b => b.Items.Count).ShouldBe(40_000);
        _time.Advance(TimeSpan.FromSeconds(1));
        Acknowledge();

        var items = sent.SelectMany(b => b.Items).ToList();
        items.Select(o => o.Event.Payload.Entries["n"].IntValue).ShouldBe(Enumerable.Range(0, 45_001).Select(n => (long)n));
        items.ShouldAllBe(o => o.Replayed, "reported while the link was down");
        var startUs = Watchpoint.Kernel.Protobuf.WpValueProto.ToMicroseconds(start);
        items[0].Event.SourceTimeUs.ShouldBe(startUs, "stamped when buffered");
        items[15_000].Event.SourceTimeUs.ShouldBe(startUs + 60_000_000);
        items[30_000].Event.SourceTimeUs.ShouldBe(startUs + 120_000_000);
        items[^1].Event.SourceTimeUs.ShouldBe(given.Event.SourceTimeUs, "the connector's own time is kept");
        buffer.Count.ShouldBe(0);

        // Reported while the link is up: not flagged.
        batcher.Enqueue(Event("d1", "door.forced", 1));
        batcher.Persist();
        _time.Advance(TimeSpan.FromSeconds(1));
        Acknowledge();
        sent[^1].Items.ShouldHaveSingleItem().Replayed.ShouldBeFalse();
    }

    [Fact]
    public void IHO_U_045_The_node_flags_only_buffered_events_older_than_the_cutoff()
    {
        var now = _time.GetUtcNow();
        var cutoff = TimeSpan.FromMinutes(15);
        Observation At(TimeSpan ago, bool replayed)
        {
            var item = Event("d1", "door.forced");
            item.Event.SourceTimeUs = Watchpoint.Kernel.Protobuf.WpValueProto.ToMicroseconds(now - ago);
            item.Replayed = replayed;
            return item;
        }

        Watchpoint.Integrations.Hosting.Internal.Protocol.NodeHostSession.IsLateReplay(At(TimeSpan.FromMinutes(16), true), now, cutoff).ShouldBeTrue();
        Watchpoint.Integrations.Hosting.Internal.Protocol.NodeHostSession.IsLateReplay(At(TimeSpan.FromMinutes(14), true), now, cutoff).ShouldBeFalse("recent enough to alarm");
        Watchpoint.Integrations.Hosting.Internal.Protocol.NodeHostSession.IsLateReplay(At(TimeSpan.FromHours(2), false), now, cutoff).ShouldBeFalse("sent live, however old its source time");
        var property = Property("d1", "a.b", 1, Watchpoint.Kernel.Protobuf.WpValueProto.ToMicroseconds(now.AddHours(-2)));
        property.Replayed = true;
        Watchpoint.Integrations.Hosting.Internal.Protocol.NodeHostSession.IsLateReplay(property, now, cutoff).ShouldBeFalse("only events are flagged; states converge by source time");
    }

    private static Observation Property(string device, string path, long value, long? sourceUs = null)
    {
        var report = new PropertyReport
        {
            Device = new DeviceKey { ServerNativeId = "s1", NativeId = device },
            Path = path,
            Value = new Watchpoint.Kernel.Protobuf.Value { IntValue = value },
        };
        if (sourceUs is { } us)
        {
            report.SourceTimeUs = us;
        }

        return new Observation { InstanceId = "i1", Property = report };
    }

    private static Observation Event(string device, string path, long n = 0)
    {
        var payload = new Watchpoint.Kernel.Protobuf.ValueMap();
        payload.Entries["n"] = new Watchpoint.Kernel.Protobuf.Value { IntValue = n };
        return new Observation { InstanceId = "i1", Event = new EventReport { Device = new DeviceKey { ServerNativeId = "s1", NativeId = device }, Path = path, Payload = payload } };
    }
}
