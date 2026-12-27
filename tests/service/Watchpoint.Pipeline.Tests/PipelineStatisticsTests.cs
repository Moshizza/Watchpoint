using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Log;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

public sealed class PipelineStatisticsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HLT_U_072_The_pipeline_statistics_count_what_was_ingested()
    {
        await using var h = new IngestHarness();
        await h.StartAsync();
        var statistics = new PipelineStatisticsSource(h.Metrics, h.Router, h.SideEffects);
        statistics.Read().Observations.ShouldBe(0);
        statistics.Read().LatencyP95Ms.ShouldBe(0);

        h.Metrics.IngestCompleted(TimeSpan.FromMilliseconds(400));
        await h.Ingest.IngestAsync([h.Property(h.Door, IngestHarness.Temperature, WpValue.Decimal(21.5m))], Ct);

        var read = statistics.Read();
        read.Observations.ShouldBe(1);
        read.Coalesced.ShouldBe(0);
        read.LatencyP95Ms.ShouldBeGreaterThanOrEqualTo(0);
        read.Backlog.ShouldBe(0);
        read.SideEffectQueues.Values.ShouldAllBe(depth => depth == 0);
        read.SideEffectQueues.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task HLT_U_073_The_event_log_statistics_measure_the_ingest_rate_and_give_nothing_without_an_answer()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero));
        var broker = new FakeStatistics();
        var source = new EventLogStatisticsSource(broker, new PipelineOptions { MinStreamBytes = 64 }, time);

        broker.Sample = broker.Sample with { StreamBytes = 1000, StreamMessages = 10, StreamLastSequence = 10 };
        (await source.ReadAsync(Ct))!.IngestBytesPerSecond.ShouldBeNull("one reading says nothing about a rate");

        time.Advance(TimeSpan.FromMinutes(1));
        broker.Sample = broker.Sample with { StreamLastSequence = 70, StreamMaxBytes = 64 };
        var read = (await source.ReadAsync(Ct))!;
        read.IngestBytesPerSecond.ShouldBe(100, "60 messages of 100 bytes in 60 s");
        read.AtFloor.ShouldBeTrue();

        broker.Fails = true;
        (await source.ReadAsync(Ct)).ShouldBeNull();
        broker.Fails = false;
        broker.IsConnected = false;
        (await source.ReadAsync(Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task PIP_U_138_Marks_do_not_count_in_the_rate_of_the_log()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero));
        var broker = new FakeStatistics();
        var source = new EventLogStatisticsSource(broker, new PipelineOptions { MinStreamBytes = 64 }, time);
        broker.Sample = broker.Sample with { StreamBytes = 1000, StreamMessages = 15, StreamMarks = 5, StreamLastSequence = 15 };
        await source.ReadAsync(Ct);

        time.Advance(TimeSpan.FromMinutes(1));
        broker.Sample = broker.Sample with { StreamMessages = 25, StreamMarks = 15, StreamLastSequence = 25 };
        (await source.ReadAsync(Ct))!.IngestBytesPerSecond.ShouldBe(0, "only marks were written");

        time.Advance(TimeSpan.FromMinutes(1));
        broker.Sample = broker.Sample with { StreamLastSequence = 85 };
        (await source.ReadAsync(Ct))!.IngestBytesPerSecond.ShouldBe(50, "60 records of 100 bytes in 120 s");
    }

    private sealed class FakeStatistics : ILogBrokerStatistics
    {
        public bool IsConnected { get; set; } = true;

        public bool Fails { get; set; }

        public BrokerStatistics Sample { get; set; } = new(10, 100, 1, 1, 0, 0, 0, 1024, []);

        public ValueTask<BrokerStatistics> ReadStatisticsAsync(string logStream, IReadOnlyList<string> streams, CancellationToken ct) =>
            Fails ? throw new BrokerUnavailableException("no answer") : ValueTask.FromResult(Sample);
    }
}
