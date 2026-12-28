using Shouldly;
using Watchpoint.Integration.Sdk.Resilience;
using Xunit;

namespace Watchpoint.Integration.Sdk.Tests;

public sealed class StopTests
{
    [Fact]
    public async Task INT_U_047_A_stop_does_not_cut_off_what_was_begun_and_waits_a_moment_for_it()
    {
        using var stop = new CancellationTokenSource();
        using var grace = new StopGrace(stop.Token);
        await stop.CancelAsync();
        grace.Token.IsCancellationRequested.ShouldBeFalse("it has a moment");

        var unfinished = new UnfinishedReports();
        await unfinished.FinishAsync();

        // One brings another, which fails: both are waited for, and the stop goes on.
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        unfinished.Add(((Func<Task>)(async () =>
        {
            await first.Task;
            unfinished.Add(second.Task);
        }))());
        var finishing = unfinished.FinishAsync();
        finishing.IsCompleted.ShouldBeFalse();
        first.SetResult();
        second.SetException(new InvalidOperationException("not stored"));
        await finishing;

        // One the sink holds for longer (a device that is not imported yet) does not hold the stop.
        unfinished.Add(new TaskCompletionSource().Task);
        var began = TimeProvider.System.GetTimestamp();
        await unfinished.FinishAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        TimeProvider.System.GetElapsedTime(began).ShouldBeGreaterThanOrEqualTo(UnfinishedReports.Patience - TimeSpan.FromMilliseconds(50));
    }
}
