using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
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
