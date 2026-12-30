using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Host.Nats;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>Whether the event log servers have a leader (spec CLU §4).</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class EventLogLeaderWatchTests
{
    [Fact]
    public async Task CLU_U_123_A_leader_that_is_missing_for_15_s_is_said_once_and_an_election_is_not()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var logs = new LogCollector();
        var ct = TestContext.Current.CancellationToken;
        using var watch = new EventLogLeaderWatch(null!, time, new LoggerFactory([logs]).CreateLogger<EventLogLeaderWatch>());
        Task Heard() => watch.CheckAsync(_ => Task.CompletedTask, ct);
        Task Silent() => watch.CheckAsync(_ => throw new InvalidOperationException("no leader"), ct);

        watch.MissingSince.ShouldBeNull("it has just begun");
        await Heard();
        var last = time.GetUtcNow();
        time.Advance(TimeSpan.FromSeconds(14.9));
        await Silent();
        watch.MissingSince.ShouldBeNull("an election takes some seconds");

        time.Advance(TimeSpan.FromSeconds(0.1));
        watch.MissingSince.ShouldBe(last);
        await Silent();
        await Silent();
        logs.WithEventId(1187).ShouldHaveSingleItem();

        await Heard();
        watch.MissingSince.ShouldBeNull();
        await Heard();
        logs.WithEventId(1188).ShouldHaveSingleItem();

        // Nobody answers at all: it does not wait longer than 2 s for one.
        var asked = watch.CheckAsync(token => new TaskCompletionSource().Task.WaitAsync(token), ct);
        time.Advance(TimeSpan.FromSeconds(2));
        await asked;
        watch.MissingSince.ShouldBeNull();
    }
}
