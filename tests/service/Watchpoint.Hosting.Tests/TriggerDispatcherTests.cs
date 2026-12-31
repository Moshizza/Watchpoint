using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Host.Modules;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.SideEffects;
using Watchpoint.Scheduling;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>The callbacks of the time triggers run through the side-effect queue (spec SCH §5, #946).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCH")]
public sealed class TriggerDispatcherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SCH_U_059_A_callback_runs_through_the_side_effect_queue_and_holds_a_worker_one_second_at_most()
    {
        var time = new FakeTimeProvider();
        var queue = new Queue();
        var dispatcher = new SideEffectTriggerDispatcher(queue, time);
        using var go = new ManualResetEventSlim();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        dispatcher.TryDispatch("reports", () =>
        {
            go.Wait(Ct); // it works long before its first wait
            ended.SetResult();
            return Task.CompletedTask;
        }).ShouldBeTrue();

        var effect = queue.Effects.ShouldHaveSingleItem();
        (effect.Class, effect.Kind, effect.MaxAttempts).ShouldBe((SideEffectClass.Background, "trigger.reports", 1));
        var worker = effect.Run(Ct);
        worker.IsCompleted.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));
        await worker.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        ended.Task.IsCompleted.ShouldBeFalse("it goes on without the worker");
        go.Set();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        queue.Full = true;
        dispatcher.TryDispatch("reports", () => Task.CompletedTask).ShouldBeFalse("the trigger service asks again later");
    }

    [Fact]
    public async Task SCH_U_069_A_due_automation_starts_within_seconds_while_six_callbacks_hang()
    {
        var start = new DateTimeOffset(2026, 1, 5, 8, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(start);
        using var metrics = new PipelineMetrics();
        await using var queue = new SideEffectQueue(new IngestOptions(), time, metrics, NullLogger<SideEffectQueue>.Instance);
        using var triggers = new TimeTriggerService(time, new CalendarService(NullLogger<CalendarService>.Instance), new InMemoryTriggerStateStore(), new DefaultLocationGeoProvider(),
            NullLogger<TimeTriggerService>.Instance, new SideEffectTriggerDispatcher(queue, time));
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var begun = new SemaphoreSlim(0);
        for (var i = 0; i < 6; i++)
        {
            triggers.Register("reports", $"slow-{i}", new TriggerSpec.At(start.AddMinutes(1)), MissedPolicy.FireOnce, async (_, _) =>
            {
                begun.Release();
                await hang.Task;
            });
        }

        triggers.Register("automations", "gate", new TriggerSpec.At(start.AddMinutes(1).AddMilliseconds(1)), MissedPolicy.FireOnce, (_, _) =>
        {
            started.SetResult();
            return ValueTask.CompletedTask;
        });

        time.Advance(TimeSpan.FromMinutes(1));
        time.Advance(TimeSpan.FromMilliseconds(1));
        for (var second = 0; second < 3; second++)
        {
            // Time passes when each of the two workers has one that hangs.
            (await begun.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
            (await begun.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
            time.Advance(TimeSpan.FromSeconds(1));
        }

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        (time.GetUtcNow() - start.AddMinutes(1)).ShouldBeLessThan(TimeSpan.FromSeconds(5));
        hang.SetResult();
    }

    private sealed class Queue : ISideEffectQueue
    {
        public List<SideEffect> Effects { get; } = [];

        public bool Full { get; set; }

        public bool TryEnqueue(SideEffect effect)
        {
            if (!Full)
            {
                Effects.Add(effect);
            }

            return !Full;
        }

        public SideEffectQueueStats GetStats() => throw new NotSupportedException();
    }
}
