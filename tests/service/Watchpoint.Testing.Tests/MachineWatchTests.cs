using System.Collections.Concurrent;
using Shouldly;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Testing.Tests;

[Trait("layer", "U")]
[Trait("spec", "TST")]
public sealed class MachineWatchTests
{
    [Fact]
    public async Task TST_U_023_Work_that_waits_counts_before_and_after_it_ran()
    {
        var queue = new ConcurrentQueue<Action>();
        using var watch = new MachineWatch(queue.Enqueue);
        await Eventually.UntilAsync(() => watch.LongestWait > TimeSpan.FromMilliseconds(50), because: "the work waits still", ct: TestContext.Current.CancellationToken);
        queue.Count.ShouldBe(1, "the next one is asked for when this one ran");

        queue.TryDequeue(out var work).ShouldBeTrue();
        work!();

        watch.LongestWait.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(50));
        watch.Describe().ShouldContain("for the thread pool");
    }
}
