using Microsoft.Extensions.Time.Testing;

namespace Watchpoint.Testing.Time;

/// <summary>
/// Lets the time of a fake clock pass until something is so, for code that works on other threads. The clock moves only when the
/// condition has not come by itself within a moment of real time: a loop that moves it as fast as it can is hours ahead before the
/// other thread has had its turn, and time limits pass that have nothing to do with the test.
/// </summary>
public static class PassingTime
{
    // What the other threads get before the clock moves again.
    private static readonly TimeSpan _moment = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(1);

    // Only so that a test that cannot end does end: no test waits for it.
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);

    /// <summary>Moves the clock by <paramref name="step"/> again and again until the condition holds.</summary>
    /// <param name="clock">The clock.</param>
    /// <param name="step">How far the clock moves at once: well below the time limits of the code under test.</param>
    /// <param name="condition">The condition.</param>
    /// <param name="because">Explanation included in the failure message.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task completing when the condition holds.</returns>
    public static Task StepUntilAsync(FakeTimeProvider clock, TimeSpan step, Func<bool> condition, string? because = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(step, TimeSpan.Zero);
        return UntilAsync(condition, () => clock.Advance(step), static () => false, because, ct);
    }

    /// <summary>
    /// Moves the clock from one timer to the next until the condition holds. It stands still while the code under test waits for no
    /// timer, so what the code does is done at exactly the time it asked for. For code that does one thing after the other: a new timer
    /// says that it has done what it had to and waits again. What works at several things at once needs <see cref="StepUntilAsync"/>.
    /// </summary>
    /// <param name="clock">The clock.</param>
    /// <param name="condition">The condition.</param>
    /// <param name="because">Explanation included in the failure message.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task completing when the condition holds.</returns>
    public static Task ToEachTimerUntilAsync(TestClock clock, Func<bool> condition, string? because = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        var timers = long.MaxValue;
        return UntilAsync(
            condition,
            () =>
            {
                timers = clock.TimersCreated;
                clock.AdvanceToNextTimer();
            },
            () => clock.TimersCreated > timers,
            because,
            ct);
    }

    private static async Task UntilAsync(Func<bool> condition, Action advance, Func<bool> waitsAgain, string? because, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var real = TimeProvider.System;
        var started = real.GetTimestamp();
        while (true)
        {
            var moment = real.GetTimestamp();
            do
            {
                if (condition())
                {
                    return;
                }

                if (waitsAgain())
                {
                    break;
                }

                await Task.Delay(_poll, real, ct).ConfigureAwait(false);
            }
            while (real.GetElapsedTime(moment) < _moment);

            if (real.GetElapsedTime(started) >= _limit)
            {
                throw new TestAssertionException($"Not so after {_limit.TotalSeconds:0} s while the time of the test passed: {because ?? "condition was not met"}.");
            }

            advance();
        }
    }
}
