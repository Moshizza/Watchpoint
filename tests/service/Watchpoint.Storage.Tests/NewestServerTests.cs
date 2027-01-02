using Shouldly;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Xunit;

namespace Watchpoint.Storage.Tests;

[Trait("layer", "U")]
[Trait("spec", "STO")]
public sealed class NewestServerTests
{
    private static readonly DateTimeOffset _start = new(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly ServerState _standby = new(ServerRole.Standby, 0);

    private readonly NewestServer _newest = new(2);

    [Fact]
    public void STO_U_051_The_primary_of_the_newest_timeline_is_used_and_an_old_one_never_again()
    {
        _newest.At(_start).ShouldBe(-1);
        _newest.Take(1, _standby, _start).Now.ShouldBe(-1);
        _newest.Take(0, Primary(5), _start).ShouldBe((-1, 0, false));

        // The other one is promoted. The old one still answers as if nothing had happened.
        _newest.Take(1, Primary(6), At(1)).ShouldBe((0, 1, false));
        _newest.Take(0, Primary(5), At(2)).ShouldBe((1, 1, true));
        _newest.At(At(2)).ShouldBe(1);

        // Not even when the new one is silent or stops: better none than the old one.
        _newest.Take(1, default, At(4)).Now.ShouldBe(1);
        _newest.Take(0, Primary(5), At(8)).Passed.ShouldBeTrue();
        _newest.At(At(8)).ShouldBe(-1);

        // It follows, and later it is promoted in its turn.
        _newest.Take(0, _standby, At(9)).Now.ShouldBe(1);
        _newest.Take(0, Primary(7), At(10)).ShouldBe((1, 0, false));
        _newest.At(At(10)).ShouldBe(0);
    }

    [Fact]
    public void STO_U_051_A_server_that_misses_one_look_is_used_on_and_one_that_is_silent_is_not()
    {
        _newest.Take(0, Primary(1), _start);
        _newest.Take(0, default, At(5)).Now.ShouldBe(0);
        _newest.At(At(6)).ShouldBe(0);
        _newest.At(At(7)).ShouldBe(-1);

        // Nobody was promoted, and it is back.
        _newest.Take(0, Primary(1), At(20));
        _newest.At(At(20)).ShouldBe(0);
    }

    [Fact]
    public void STO_U_051_A_primary_that_was_told_to_follow_is_left_at_once()
    {
        _newest.Take(0, Primary(3), _start);
        _newest.Take(0, _standby, At(1)).ShouldBe((0, -1, false));
        _newest.Take(1, Primary(4), At(2)).ShouldBe((-1, 1, false));
    }

    [Fact]
    public void STO_U_051_The_same_server_under_another_name_takes_over_when_the_first_name_is_silent()
    {
        _newest.Take(0, Primary(3), _start);
        _newest.Take(1, Primary(3), At(1)).Now.ShouldBe(0);
        _newest.Take(1, Primary(3), At(7)).ShouldBe((0, 1, false));
    }

    [Fact]
    public void STO_U_052_Only_a_database_with_several_servers_gets_other_settings()
    {
        var one = PostgresDataSources.ConnectionString(Database());
        (one.Timeout, one.CommandTimeout, one.TcpKeepAlive, one.Options, one.TargetSessionAttributes).ShouldBe((15, 30, false, null, null));

        var several = PostgresDataSources.PerServer(Database("db2:5433", "[::1]:5434", "fe80::1"));
        several.Select(s => (s.Host, s.Port)).ShouldBe([("db1", 5432), ("db2", 5433), ("[::1]", 5434), ("fe80::1", 5432)]);
        several.ShouldAllBe(s => s.Timeout == 5 && s.CommandTimeout == 20 && s.TcpKeepAlive && s.Options == "-c synchronous_commit=on" && s.TargetSessionAttributes == null);
    }

    private static DateTimeOffset At(int seconds) => _start.AddSeconds(seconds);

    private static ServerState Primary(long timeline) => new(ServerRole.Primary, timeline);

    private static DatabaseDefinition Database(params string[] others) =>
        new("default", "postgres", "db1", 5432, "watchpoint", "wp", null, TlsMode.Prefer, null, others, 20);
}
