using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Internal.Evaluation;
using Xunit;

namespace Watchpoint.Rights.Tests;

/// <summary>Rights that begin or end with time announce themselves like any other change (spec RGT §6).</summary>
public sealed class ScheduleWatchTests
{
    private const string View = "operate.devices.view";

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task RGT_U_120_The_end_and_the_beginning_of_a_schedule_are_told_at_that_moment()
    {
        using var h = new Harness();
        h.Calendars.Daily("shift", 8, 18);
        var u = h.NewUser();
        var other = h.NewUser();
        await h.Give(u, Harness.Grant(u, View, schedule: "shift"));
        await h.Give(other, Harness.Grant(other, View));
        h.Evaluator.WatchSchedules();

        h.Time.Advance(TimeSpan.FromHours(6) - Second); // one second before 18:00
        h.Sink.Calls.ShouldBeEmpty();
        h.Time.Advance(Second);
        h.Sink.Calls.ShouldHaveSingleItem().ShouldBe([u]);

        h.Sink.Calls.Clear();
        h.Time.Advance(TimeSpan.FromHours(14) - Second); // one second before 08:00
        h.Sink.Calls.ShouldBeEmpty();
        h.Time.Advance(Second);
        h.Sink.Calls.ShouldHaveSingleItem().ShouldBe([u]);
    }

    [Fact]
    public async Task RGT_U_121_A_schedule_edited_meanwhile_moves_the_moment()
    {
        using var h = new Harness();
        h.Calendars.Daily("shift", 8, 18);
        var u = h.NewUser();
        await h.Give(u, Harness.Grant(u, View, schedule: "shift"));
        h.Evaluator.WatchSchedules();

        h.Calendars.Daily("shift", 8, 14);
        h.Sink.Calls.Clear();
        h.Time.Advance(TimeSpan.FromHours(2));
        h.Sink.Calls.ShouldHaveSingleItem().ShouldBe([u]);

        // A grant given afterwards is watched too.
        h.Calendars.Daily("late", 15, 16);
        var late = h.NewUser();
        await h.Give(late, Harness.Grant(late, View, schedule: "late"));
        h.Sink.Calls.Clear();
        h.Time.Advance(TimeSpan.FromHours(1));
        h.Sink.Calls.ShouldHaveSingleItem().ShouldBe([late]);
    }

    [Fact]
    public async Task RGT_U_122_Nothing_is_told_when_what_is_in_force_stays_the_same()
    {
        using var h = new Harness();
        h.Calendars.Daily("shift", 8, 18);
        var u = h.NewUser();
        var admin = h.NewUser(admin: true);
        await h.Give(u, Harness.Grant(u, View), Harness.Grant(u, View, schedule: "shift"));
        await h.Give(admin, Harness.Grant(admin, View, schedule: "shift"));
        h.Evaluator.WatchSchedules();

        h.Time.Advance(TimeSpan.FromDays(1));

        h.Sink.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task RGT_U_123_The_validity_of_a_user_begins_and_ends_their_rights()
    {
        using var h = new Harness();
        var u = UserId.New();
        h.Users.Set(u, new RightsUser(UserKind.Person, true, false, Harness.Noon.AddHours(1), Harness.Noon.AddHours(2)));
        await h.Give(u, Harness.Grant(u, View));
        h.Evaluator.WatchSchedules();

        h.Time.Advance(TimeSpan.FromHours(1));
        h.Sink.Calls.ShouldHaveSingleItem().ShouldBe([u]);
        h.Time.Advance(TimeSpan.FromHours(1));
        h.Sink.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task RGT_U_124_Many_users_of_the_same_second_are_told_in_batches()
    {
        using var h = new Harness();
        h.Calendars.Daily("shift", 8, 18);
        for (var i = 0; i < RightsEvaluator.NotifyBatch + 1; i++)
        {
            var u = h.NewUser();
            await h.Give(u, Harness.Grant(u, View, schedule: "shift"));
        }

        h.Evaluator.WatchSchedules();

        h.Time.Advance(TimeSpan.FromHours(6));
        h.Sink.Calls.ShouldHaveSingleItem().Count.ShouldBe(RightsEvaluator.NotifyBatch);

        await Watchpoint.Testing.Async.Eventually.UntilAsync(
            () =>
            {
                h.Time.Advance(RightsEvaluator.NotifyPause);
                return h.Sink.Calls.Count == 2;
            }, because: "the second batch", ct: TestContext.Current.CancellationToken);
        h.Sink.Calls[1].Count.ShouldBe(1);
    }
}
