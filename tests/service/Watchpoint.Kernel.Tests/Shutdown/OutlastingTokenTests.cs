using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Shutdown;
using Xunit;

namespace Watchpoint.Kernel.Tests.Shutdown;

/// <summary>What may outlast a stop (spec K §2.10).</summary>
public sealed class OutlastingTokenTests
{
    private static readonly TimeSpan _by = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task K_U_064_OutlastingToken_ends_only_so_long_after_the_stop()
    {
        var clock = new FakeTimeProvider();
        using var stop = new CancellationTokenSource();
        using var token = new OutlastingToken(_by, clock, stop.Token);

        clock.Advance(TimeSpan.FromHours(1));
        token.Token.IsCancellationRequested.ShouldBeFalse("nothing ends without a stop");
        await stop.CancelAsync();
        clock.Advance(_by - TimeSpan.FromMilliseconds(1));
        token.Token.IsCancellationRequested.ShouldBeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        token.Token.IsCancellationRequested.ShouldBeTrue();

        // Begun when the stop is there already: the same time, from now on.
        using var late = new OutlastingToken(_by, clock, stop.Token);
        late.Token.IsCancellationRequested.ShouldBeFalse();
        clock.Advance(_by);
        late.Token.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task K_U_064_A_stop_after_the_work_ended_does_nothing()
    {
        using var stop = new CancellationTokenSource();
        var token = new OutlastingToken(_by, TimeProvider.System, stop.Token);
        token.Dispose();
        await Should.NotThrowAsync(stop.CancelAsync);
    }
}
