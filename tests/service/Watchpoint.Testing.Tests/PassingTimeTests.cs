using Shouldly;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Testing.Tests;

[Trait("layer", "U")]
[Trait("spec", "TST")]
public sealed class PassingTimeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TST_U_027_From_timer_to_timer_everything_happens_exactly_when_it_was_asked_for()
    {
        var clock = new TestClock();
        var at = new List<TimeSpan>();
        var work = Task.Run(async () =>
        {
            for (var seconds = 1; seconds <= 3600; seconds *= 60)
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), clock, Ct);

                // Real work takes its time; the clock does not go on meanwhile.
                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, Ct);
                at.Add(clock.GetUtcNow() - TestClock.DefaultStart);
            }
        }, Ct);

        await PassingTime.ToEachTimerUntilAsync(clock, () => work.IsCompleted, ct: Ct);

        at.ShouldBe([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(61), TimeSpan.FromSeconds(3661)]);
    }

    [Fact]
    public async Task TST_U_027_The_clock_moves_by_steps_only_while_the_condition_does_not_hold()
    {
        var clock = new TestClock();
        await PassingTime.StepUntilAsync(clock, TimeSpan.FromSeconds(1), () => true, ct: Ct);
        clock.GetUtcNow().ShouldBe(TestClock.DefaultStart);

        await PassingTime.StepUntilAsync(clock, TimeSpan.FromSeconds(1), () => clock.GetUtcNow() >= TestClock.DefaultStart.AddSeconds(3), ct: Ct);
        clock.GetUtcNow().ShouldBe(TestClock.DefaultStart.AddSeconds(3));
    }

    [Fact]
    public void TST_U_028_The_clock_knows_its_next_timer()
    {
        var clock = new TestClock();
        clock.NextTimer.ShouldBeNull();
        clock.AdvanceToNextTimer();
        clock.GetUtcNow().ShouldBe(TestClock.DefaultStart, "nothing to go to");

        var ticks = 0;
        using var periodic = clock.CreateTimer(_ => ticks++, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(4));
        var once = clock.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(12), Timeout.InfiniteTimeSpan);
        After(10);
        After(12);
        ticks.ShouldBe(1);
        After(14);
        ticks.ShouldBe(2);

        // Changed, stopped and disposed.
        once.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        Next().ShouldBe(15);
        once.Dispose();
        Next().ShouldBe(18);
        periodic.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        clock.NextTimer.ShouldBeNull();

        void After(double seconds)
        {
            Next().ShouldBe(seconds);
            clock.AdvanceToNextTimer();
            clock.GetUtcNow().ShouldBe(TestClock.DefaultStart.AddSeconds(seconds));
        }

        double? Next() => (clock.NextTimer - TestClock.DefaultStart)?.TotalSeconds;
    }
}
