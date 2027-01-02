using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Pipeline.Internal.Log;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class LogWriteStatusTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void PIP_U_156_What_the_log_did_not_take_is_one_record_for_each_outage()
    {
        using var metrics = new PipelineMetrics(time: _time);
        var status = metrics.Writes;
        var from = _time.GetUtcNow();
        metrics.Observation("c", IngestOutcome.Rejected, PipelineErrors.RecordTooLargeCode);
        status.Unrecorded.ShouldBeNull("only what the log did not take");

        for (var i = 0; i < 3; i++)
        {
            metrics.Observation("c", IngestOutcome.Rejected, PipelineErrors.LogUnavailableCode);
            _time.Advance(TimeSpan.FromSeconds(30));
            status.ToTell().ShouldBeNull("the outage goes on");
        }

        _time.Advance(TimeSpan.FromSeconds(30));
        var told = status.ToTell()!;
        (told.Count, told.From, told.To).ShouldBe((3, from, from.AddSeconds(60)));

        // The log did not take the record either, and more is lost meanwhile: the record stays as it was sent.
        metrics.Observation("c", IngestOutcome.Rejected, PipelineErrors.LogUnavailableCode);
        status.ToTell().ShouldBe(told);
        status.Unrecorded!.Count.ShouldBe(4);

        status.Told(told.Id);
        status.Told(Guid.NewGuid());
        status.Unrecorded!.Count.ShouldBe(1);
        _time.Advance(LogWriteStatus.Quiet);
        var next = status.ToTell()!;
        next.Id.ShouldNotBe(told.Id);
        status.Told(next.Id);
        status.Unrecorded.ShouldBeNull();
    }

    [Fact]
    public void PIP_U_157_A_stream_that_refuses_is_known_until_it_takes_a_record()
    {
        var status = new LogWriteStatus(_time);
        var since = _time.GetUtcNow();
        status.Tries("WP_LOG");
        _time.Advance(TimeSpan.FromSeconds(9));
        status.Refused.ShouldBeEmpty("a new leader is chosen");
        status.Tries("WP_LOG");
        _time.Advance(LogWriteStatus.Silent - TimeSpan.FromSeconds(9));
        status.Refused.ShouldBe([new StreamRefusal("WP_LOG", since)]);

        status.Refuses("WP_CFG");
        status.Refuses("WP_LOG");
        _time.Advance(TimeSpan.FromHours(3));
        status.Refused.ShouldBe([new StreamRefusal("WP_CFG", since + LogWriteStatus.Silent), new StreamRefusal("WP_LOG", since)], "that nobody asks does not make it well");

        status.Takes("WP_LOG");
        status.Refused.Select(r => r.Stream).ShouldBe(["WP_CFG"]);
    }

    [Fact]
    public async Task PIP_U_177_A_log_that_goes_while_nobody_writes_is_known_until_it_writes_again()
    {
        using var log = new PipelineHarness();
        var (broker, status) = (log.Broker, log.Metrics.Writes);
        var probe = new LogWriteProbe(broker, log.Metrics, log.Options, log.Time);
        string[] Refused() => [.. status.Refused.Select(r => r.Stream[(r.Stream.IndexOf("WP_", StringComparison.Ordinal))..])];
        async Task LooksAsync(TimeSpan time)
        {
            for (var left = time; left > TimeSpan.Zero; left -= LogWriteProbe.Interval)
            {
                log.Time.Advance(LogWriteProbe.Interval);
                await probe.LookAsync(TestContext.Current.CancellationToken);
            }
        }

        // A log in use is left alone, a quiet one gets one mark at each look; the other streams none.
        await log.Writer.AppendAsync([log.Envelope(1, PipelineHarness.DeviceIn(3))], TestContext.Current.CancellationToken);
        log.Time.Advance(TimeSpan.FromSeconds(4));
        (await probe.LookAsync(TestContext.Current.CancellationToken)).ShouldBe(TimeSpan.FromSeconds(1));
        broker.Messages(log.LogStreamName).Count.ShouldBe(1);
        await LooksAsync(TimeSpan.FromSeconds(10));
        broker.Messages(log.LogStreamName).Select(m => LogNaming.IsMark(m.Subject)).ShouldBe([false, true, true]);
        broker.Messages(log.Naming.StreamName(LogStream.Cfg)).ShouldBeEmpty();

        // Another node writes: this one need not.
        probe.Saw(log.LogStreamName, 3);
        probe.Saw(log.Naming.StreamName(LogStream.Cfg), 9);
        log.Time.Advance(LogWriteProbe.Interval);
        probe.Saw(log.LogStreamName, 4);
        await probe.LookAsync(TestContext.Current.CancellationToken);
        broker.Messages(log.LogStreamName).Count.ShouldBe(3);

        // It goes: nothing is written by anybody.
        broker.PublishFault = (_, _) => Fakes.PublishFault.Lost;
        await LooksAsync(LogWriteStatus.Silent);
        Refused().ShouldBeEmpty("tried for 10 s");
        await LooksAsync(LogWriteProbe.Interval);
        Refused().ShouldBe(["WP_LOG"]);
        await LooksAsync(TimeSpan.FromMinutes(10));
        Refused().ShouldBe(["WP_LOG"]);

        // Another stream refused a record and nobody asks it again: the looks find out that it writes.
        status.Refuses(log.Naming.StreamName(LogStream.Cfg));
        await LooksAsync(TimeSpan.FromMinutes(10));
        Refused().ShouldBe(["WP_CFG", "WP_LOG"]);
        broker.PublishFault = null;
        await LooksAsync(LogWriteProbe.Interval);
        Refused().ShouldBeEmpty();
        await LooksAsync(TimeSpan.FromMinutes(1));
        broker.Messages(log.Naming.StreamName(LogStream.Cfg)).Count.ShouldBe(1, "then it is left alone again");
    }

    [Fact]
    public async Task PIP_U_182_A_timer_that_ends_a_moment_early_does_not_cost_a_whole_interval()
    {
        using var log = new PipelineHarness();
        var probe = new LogWriteProbe(log.Broker, log.Metrics, log.Options, log.Time);
        await log.Writer.AppendAsync([log.Envelope(1, PipelineHarness.DeviceIn(3))], TestContext.Current.CancellationToken);

        var early = TimeSpan.FromMilliseconds(0.1);
        log.Time.Advance(LogWriteProbe.Interval - early);
        var rest = await probe.LookAsync(TestContext.Current.CancellationToken);
        rest.ShouldBe(early);
        log.Broker.Messages(log.LogStreamName).Count.ShouldBe(1);

        log.Time.Advance(rest);
        (await probe.LookAsync(TestContext.Current.CancellationToken)).ShouldBe(LogWriteProbe.Interval);
        log.Broker.Messages(log.LogStreamName).Count.ShouldBe(2);
    }
}
