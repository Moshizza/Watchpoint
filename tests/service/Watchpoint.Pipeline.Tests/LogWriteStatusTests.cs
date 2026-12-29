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
        status.Refuses("WP_LOG");
        _time.Advance(TimeSpan.FromSeconds(90));
        status.Refuses("WP_LOG");
        status.Refuses("WP_CFG");
        _time.Advance(TimeSpan.FromSeconds(90));
        status.Refused.ShouldBe([new StreamRefusal("WP_CFG", since.AddSeconds(90)), new StreamRefusal("WP_LOG", since)]);

        status.Takes("WP_LOG");
        status.Refused.Select(r => r.Stream).ShouldBe(["WP_CFG"]);
        _time.Advance(TimeSpan.FromSeconds(30));
        status.Refused.ShouldBeEmpty("nobody asked it for two minutes: nobody knows");
    }
}
