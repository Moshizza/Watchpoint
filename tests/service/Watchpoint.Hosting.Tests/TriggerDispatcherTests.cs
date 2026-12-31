using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Host.Modules;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>The callbacks of the time triggers run through the side-effect queue (spec SCH §5, #946).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCH")]
public sealed class TriggerDispatcherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SCH_U_059_A_callback_runs_through_the_side_effect_queue_and_holds_a_worker_ten_seconds_at_most()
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
        time.Advance(SideEffectTriggerDispatcher.HoldsWorker);
        await worker.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        ended.Task.IsCompleted.ShouldBeFalse("it goes on without the worker");
        go.Set();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        queue.Full = true;
        dispatcher.TryDispatch("reports", () => Task.CompletedTask).ShouldBeFalse("the trigger service asks again later");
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
