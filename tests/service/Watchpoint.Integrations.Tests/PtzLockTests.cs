using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Ptz;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Time;

namespace Watchpoint.Integrations.Tests;

/// <summary>Who moves a camera, and when it stops (VID §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "VID")]
public sealed class PtzLockTests : IAsyncDisposable
{
    private static readonly PtzOperation _left = new PtzOperation.ContinuousMove(-0.5, 0, 0, TimeSpan.FromHours(1));
    private static readonly PtzOperation _stop = new PtzOperation.Stop();
    private static readonly PtzOperation _home = new PtzOperation.Home();
    private readonly TestClock _clock = new();
    private readonly List<PtzOperation> _done = [];
    private readonly List<string> _failedStops = [];
    private readonly ConnectionId _connection = ConnectionId.New();
    private readonly PtzLocks _locks;
    private Error? _refusal;
    private long _number;

    public PtzLockTests() => _locks = new PtzLocks(_clock, TimeSpan.FromSeconds(30), (_, _, error) => _failedStops.Add(error));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PtzCaller Alice { get; } = new(AuditActor.User(TestIds.Uuid(1), "Alice"), "Alice", 5, TestIds.Uuid(11), 0);

    private static PtzCaller Bob { get; } = new(AuditActor.User(TestIds.Uuid(2), "Bob"), "Bob", 5, TestIds.Uuid(12), 0);

    private static PtzCaller Chief { get; } = new(AuditActor.User(TestIds.Uuid(3), "Chief"), "Chief", 9, TestIds.Uuid(13), 0);

    public ValueTask DisposeAsync() => _locks.DisposeAsync();

    [Fact]
    public async Task VID_U_016_The_first_who_moves_a_camera_has_it()
    {
        (await MoveAsync(Alice, _home)).Value.Taken.ShouldBeTrue();
        (await MoveAsync(Alice, _home)).Value.Taken.ShouldBeFalse("they have it already");

        var first = (await MoveAsync(Bob, _home)).Value;
        var refused = first.Refused!;
        first.FirstRefusal.ShouldBeTrue();
        (await MoveAsync(Bob, _home)).Value.FirstRefusal.ShouldBeFalse("one record for each lock");

        refused.Code.Value.ShouldBe(PtzErrors.Locked);
        refused.Args["by"].ShouldBe("Alice");
        refused.Args["until"].ShouldBe(_clock.GetUtcNow().AddSeconds(30).ToString("o"));
        _done.Count.ShouldBe(2);
        (await MoveAsync(Bob, _home, camera: "cam-2")).Value.Taken.ShouldBeTrue("another camera");
    }

    [Fact]
    public async Task VID_U_017_A_higher_priority_takes_it_and_keeps_it()
    {
        await MoveAsync(Alice, _left);

        var taken = (await MoveAsync(Chief, _home)).Value;
        taken.Taken.ShouldBeTrue();
        taken.From!.Name.ShouldBe("Alice", "she is told");

        (await MoveAsync(Alice, _stop)).Value.Refused!.Args["by"].ShouldBe("Chief");
        _clock.Advance(TimeSpan.FromSeconds(2));
        _done.Select(o => o.GetType()).ShouldBe([typeof(PtzOperation.ContinuousMove), typeof(PtzOperation.Home)], "the move of before is not stopped any more: the camera goes home");
    }

    [Fact]
    public async Task VID_U_018_An_equal_priority_waits()
    {
        await MoveAsync(Chief, _home);

        (await MoveAsync(Bob with { Priority = 9 }, _home)).Value.Refused!.Code.Value.ShouldBe(PtzErrors.Locked);
        (await MoveAsync(Chief with { Source = TestIds.Uuid(15) }, _home)).Value.Refused.ShouldBeNull("the same person from another session");
    }

    [Fact]
    public async Task VID_U_019_A_camera_is_free_when_nobody_moved_it_for_the_hold_time()
    {
        await MoveAsync(Alice, _home);
        _clock.Advance(TimeSpan.FromSeconds(29));
        (await MoveAsync(Bob, _home)).Value.Refused.ShouldNotBeNull();
        await MoveAsync(Alice, _home);
        _clock.Advance(TimeSpan.FromSeconds(29));
        (await MoveAsync(Bob, _home)).Value.Refused.ShouldNotBeNull("every move counts anew; what was refused does not");
        _clock.Advance(TimeSpan.FromSeconds(1));

        (await MoveAsync(Bob, _home)).Value.Taken.ShouldBeTrue();
    }

    [Fact]
    public async Task VID_U_080_The_holder_lets_go()
    {
        await MoveAsync(Alice, _home);
        await _locks.LetGoAsync(_connection, new DeviceKey("srv", "cam-1"), Bob.Id);
        (await MoveAsync(Bob, _home)).Value.Refused.ShouldNotBeNull("he had nothing to let go");

        _locks.StateOf(_connection, new DeviceKey("srv", "cam-1")).ShouldBe(new PtzState(Alice.Id, "Alice", _clock.GetUtcNow().AddSeconds(30)));
        await _locks.LetGoAsync(_connection, new DeviceKey("srv", "cam-1"), Alice.Id);
        _locks.StateOf(_connection, new DeviceKey("srv", "cam-1")).ShouldBe(PtzState.Free);

        var next = (await MoveAsync(Bob, _home)).Value;
        next.Taken.ShouldBeTrue();
        next.From.ShouldBeNull("nobody lost it");
    }

    [Fact]
    public async Task VID_U_020_A_camera_stops_a_second_after_the_last_word()
    {
        await MoveAsync(Alice, _left);
        ((PtzOperation.ContinuousMove)_done.Single()).Limit.ShouldBe(PtzLocks.Silence, "the connector stops it too, whatever was asked for");
        for (var i = 0; i < 5; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(900));
            await MoveAsync(Alice, _left);
        }

        _done.ShouldAllBe(o => o is PtzOperation.ContinuousMove);
        _clock.Advance(TimeSpan.FromSeconds(1));

        await Eventually.UntilAsync(() => _done[^1] is PtzOperation.Stop, ct: Ct);
        _clock.Advance(TimeSpan.FromMinutes(1));
        _done.Count(o => o is PtzOperation.Stop).ShouldBe(1);
    }

    [Fact]
    public async Task VID_U_142_A_timer_that_is_a_little_early_stops_the_camera_all_the_same()
    {
        // The timers of the system count whole milliseconds, its clock does not: about every second one is early.
        var clock = new EarlyTimers();
        await using var locks = new PtzLocks(clock, TimeSpan.FromSeconds(30), (_, _, error) => _failedStops.Add(error));
        await locks.RunAsync(_connection, new DeviceKey("", "cam-1"), Alice with { Number = 1 }, _left, (o, _) =>
        {
            _done.Add(o);
            return Task.FromResult(Result.Success());
        }, Ct);

        clock.Advance(TimeSpan.FromMilliseconds(999));

        _done[^1].ShouldBe(_stop);
    }

    [Fact]
    public async Task VID_U_020_A_stop_ends_it_and_a_move_that_was_overtaken_does_not_start_it_again()
    {
        await MoveAsync(Alice with { Number = 7 }, _left, numbered: true);
        await MoveAsync(Alice with { Number = 9 }, _stop, numbered: true);

        (await MoveAsync(Alice with { Number = 8 }, _left, numbered: true)).IsSuccess.ShouldBeTrue();

        _done.Count.ShouldBe(2);
        _clock.Advance(TimeSpan.FromSeconds(5));
        _done.Count.ShouldBe(2);
        (await MoveAsync(Alice with { Source = TestIds.Uuid(14), Number = 1 }, _left, numbered: true)).Value.Taken.ShouldBeFalse();
        _done.Count.ShouldBe(3, "another connection of the same person counts for itself");
    }

    [Fact]
    public async Task VID_U_091_What_a_client_moves_stops_at_once_when_it_is_gone()
    {
        var camera = new DeviceKey("srv", "cam-1");
        await MoveAsync(Alice with { Number = 3 }, _left, numbered: true);
        await _locks.EndAsync(_connection, camera, Bob.Source);
        _done.Count.ShouldBe(1, "Bob moves nothing");

        await _locks.EndAsync(_connection, camera, Alice.Source);
        _done[^1].ShouldBeOfType<PtzOperation.Stop>();
        await MoveAsync(Alice with { Number = 4 }, _left, numbered: true);
        _done.Count.ShouldBe(2, "it was still on its way when the client left");
        _locks.StateOf(_connection, camera).By.ShouldBe(Alice.Id, "she has it until the hold time is over, or from another client");

        await MoveAsync(Alice with { Source = TestIds.Uuid(14) }, _home);
        await _locks.EndAsync(_connection, camera, TestIds.Uuid(14));
        _done.Count.ShouldBe(3, "a camera that goes home is not stopped");
    }

    [Fact]
    public async Task VID_U_078_What_the_camera_refuses_does_not_take_it_and_an_uncertain_move_is_stopped()
    {
        _refusal = VideoProviderErrors.UnsupportedError("ptz");
        (await MoveAsync(Alice, _left)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _done.Count.ShouldBe(1);

        _refusal = VideoProviderErrors.SourceFailedError();
        await MoveAsync(Alice, _left);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Eventually.UntilAsync(() => _failedStops.Count == 1, ct: Ct);
        _done[^1].ShouldBeOfType<PtzOperation.Stop>();
        _failedStops.ShouldBe([VideoProviderErrors.SourceFailed]);

        _refusal = null;
        (await MoveAsync(Bob, _home)).Value.Taken.ShouldBeTrue("Alice never got it");
    }

    [Fact]
    public async Task VID_U_079_A_connection_that_leaves_the_node_leaves_no_lock()
    {
        await MoveAsync(Alice, _left);

        _locks.Forget(_connection);

        _clock.Advance(TimeSpan.FromSeconds(5));
        _done.Count.ShouldBe(1, "the next node moves the camera now");
        (await MoveAsync(Bob, _home)).Value.Taken.ShouldBeTrue();
    }

    private Task<Result<PtzOutcome>> MoveAsync(PtzCaller caller, PtzOperation operation, string camera = "cam-1", bool numbered = false) =>
        _locks.RunAsync(_connection, new DeviceKey("srv", camera), numbered ? caller : caller with { Number = ++_number }, operation,
            (o, _) =>
            {
                _done.Add(o);
                return Task.FromResult(_refusal is { } no ? Result.Failure(no) : Result.Success());
            }, Ct);

    private sealed class EarlyTimers : Microsoft.Extensions.Time.Testing.FakeTimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime - TimeSpan.FromMilliseconds(1), period);
    }
}
