using System.Runtime.CompilerServices;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>What a node knows of the runs, while the log goes on (spec AUT §7).</summary>
public sealed class RunStoreTests : IDisposable
{
    private readonly Harness _h = new();
    private long _sequence;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task AUT_U_184_A_run_is_in_one_place_at_every_moment()
    {
        var store = new RunStore();
        var automation = AutomationId.New();
        var run = AutomationRunId.New();
        Apply(store, AutomationRecords.StartRequested, Request(automation), run);
        var current = new StrongBox<AutomationRunId>(run);
        var reading = Task.Run(() =>
        {
            for (var looked = 0; looked < 200_000; looked++)
            {
                var place = store.PlaceOf(Volatile.Read(ref current).Value);
                object?[] places = [place.Open, place.Queued, place.Asked, place.Ended];
                places.Count(p => p is not null).ShouldBe(1);
                place.IsNowhere.ShouldBeFalse();
            }
        }, Harness.Ct);

        for (var n = 0; !reading.IsCompleted; n++)
        {
            var start = new RunStart(run, automation, 1, _h.Time.GetUtcNow(), [], null, new Dictionary<string, WpValue>());
            if (n % 2 == 0)
            {
                Apply(store, AutomationRecords.StartSkipped, new StartSkippedBody(automation, AutomationErrors.StartDisabled, 0, start.RequestedAt, 1, run, 1), run);
            }
            else
            {
                Apply(store, AutomationRecords.RunQueued, new RunQueuedBody(start, 0), run);
                Apply(store, AutomationRecords.RunStarted, new RunStartedBody(start, new Dictionary<string, WpValue>(), null, 0), run);
                Apply(store, AutomationRecords.RunFinished, new RunFinishedBody(run, RunStatus.Succeeded, null, null, null), run);
            }

            run = AutomationRunId.New();
            Apply(store, AutomationRecords.StartRequested, Request(automation), run);
            Volatile.Write(ref current, new StrongBox<AutomationRunId>(run));
        }

        await reading;
    }

    private StartRequestedBody Request(AutomationId automation) => new(automation, 1, _h.Time.GetUtcNow(), new Dictionary<string, WpValue>());

    /// <summary>The next record of the log; a request has the id of its run.</summary>
    private void Apply<T>(RunStore store, string kind, T body, AutomationRunId run) => store.Apply(
        new LogRecord(++_sequence, new LogEnvelope(kind == AutomationRecords.StartRequested ? run.Value : Guid.CreateVersion7(), kind, _h.Time.GetUtcNow(), null, 0, null, null,
            RecordOrigin.System, new RecordCorrelation(AutomationRun: run), _h.Records.SerializeBody(kind, body))), _h.Records);
}
