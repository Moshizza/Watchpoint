using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Identity.Internal;

namespace Watchpoint.Identity.Tests;

public sealed class SignInStatisticsTests
{
    [Fact]
    public void HLT_U_074_Refused_sign_ins_are_counted_over_the_last_hour()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero));
        var counter = new SignInFailureCounter(time);
        counter.FailedSignInsLastHour().ShouldBe(0);

        counter.Add();
        counter.Add();
        time.Advance(TimeSpan.FromMinutes(30));
        counter.Add();
        counter.FailedSignInsLastHour().ShouldBe(3);

        time.Advance(TimeSpan.FromMinutes(31));
        counter.FailedSignInsLastHour().ShouldBe(1);
        time.Advance(TimeSpan.FromMinutes(30));
        counter.FailedSignInsLastHour().ShouldBe(0);
    }
}
