using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integrations.Hosting.Contracts;
using Xunit;

namespace Watchpoint.Scripting.Tests.NodeSide;

/// <summary>SCR-U-001, SCR-U-002: supervision of the script host process through IHO's ProcessSupervisor (fake processes).</summary>
public sealed class SupervisionTests
{
    private static readonly ProcessSupervisorSettings _settings = new(
        TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], 3, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly FakeLauncher _launcher = new();

    [Fact]
    public async Task SCR_U_001_Host_is_ready_with_its_one_time_token_and_restarted_with_delays()
    {
        await using var supervisor = Create();
        var events = Record(supervisor);
        supervisor.Start();
        supervisor.State.ShouldBe(HostState.Starting);
        var first = _launcher.Started[0];
        first.Start.Arguments.ShouldBe(["--pipe", "endpoint"]);
        first.Start.Limits.MemoryLimitMb.ShouldBe(2048);
        var token = first.Start.Environment["TOKEN"];
        token.Length.ShouldBeGreaterThan(20);

        // A wrong token is refused and uses the token up.
        supervisor.Accept("wrong").ShouldBe(0);
        supervisor.Accept(token).ShouldBe(0);
        supervisor.Restart();
        var second = _launcher.Started[1];
        var generation = supervisor.Accept(second.Start.Environment["TOKEN"]);
        generation.ShouldBeGreaterThan(0);
        supervisor.Ready(generation);
        supervisor.State.ShouldBe(HostState.Ready);

        // Exit → back-off 1 s, then 2 s.
        second.Exit(139);
        supervisor.State.ShouldBe(HostState.Backoff);
        events.ShouldContain(e => e.Kind == "exited" && e.ExitCode == 139);
        _time.Advance(TimeSpan.FromMilliseconds(999));
        _launcher.Started.Count.ShouldBe(2);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        _launcher.Started.Count.ShouldBe(3);
        _launcher.Started[2].Exit(1);
        _time.Advance(TimeSpan.FromSeconds(2));
        _launcher.Started.Count.ShouldBe(4);

        // Ready timeout: never opens its session → killed and restarted.
        _time.Advance(TimeSpan.FromSeconds(15));
        _launcher.Started[3].Killed.ShouldBeTrue();
        events.ShouldContain(e => e.Kind == "exited" && e.Detail == "readyTimeout");
    }

    [Fact]
    public async Task SCR_U_001_A_silent_host_is_killed_as_hung()
    {
        await using var supervisor = Create();
        var events = Record(supervisor);
        supervisor.Start();
        var generation = supervisor.Accept(_launcher.Started[0].Start.Environment["TOKEN"]);
        supervisor.Ready(generation);

        _time.Advance(TimeSpan.FromSeconds(20));
        supervisor.Alive(generation);
        _time.Advance(TimeSpan.FromSeconds(20));
        supervisor.State.ShouldBe(HostState.Ready);
        _time.Advance(TimeSpan.FromSeconds(10));

        _launcher.Started[0].Killed.ShouldBeTrue();
        events.ShouldContain(e => e.Kind == "exited" && e.Detail == "hung");
        supervisor.State.ShouldBe(HostState.Backoff);

        // Messages of the old generation are ignored.
        supervisor.Alive(generation);
        supervisor.LinkLost(generation);
        supervisor.State.ShouldBe(HostState.Backoff);
    }

    [Fact]
    public async Task SCR_U_002_Crash_loop_faults_the_host_until_its_cooldown()
    {
        await using var supervisor = Create();
        var events = Record(supervisor);
        supervisor.Start();
        _launcher.Started[0].Exit(1);
        _time.Advance(TimeSpan.FromSeconds(1));
        _launcher.Started[1].Exit(1);
        _time.Advance(TimeSpan.FromSeconds(2));
        _launcher.Started[2].Exit(1);

        supervisor.State.ShouldBe(HostState.Faulted);
        events.ShouldContain(e => e.Kind == "crashLoop");
        _time.Advance(TimeSpan.FromMinutes(9));
        _launcher.Started.Count.ShouldBe(3);
        _time.Advance(TimeSpan.FromMinutes(1));
        _launcher.Started.Count.ShouldBe(4);
        supervisor.State.ShouldBe(HostState.Starting);
        supervisor.Restarts.ShouldBe(3);
    }

    [Fact]
    public async Task SCR_U_002_Stop_ends_supervision_and_a_manual_restart_ends_a_crash_loop()
    {
        await using var supervisor = Create();
        supervisor.Start();
        for (var i = 0; i < 3; i++)
        {
            _launcher.Started[^1].Exit(1);
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        supervisor.State.ShouldBe(HostState.Faulted);
        supervisor.Restart();
        supervisor.State.ShouldBe(HostState.Starting);

        await supervisor.StopAsync(TimeSpan.Zero, CancellationToken.None);
        supervisor.State.ShouldBe(HostState.Stopped);
        _launcher.Started[^1].Killed.ShouldBeTrue();
        _time.Advance(TimeSpan.FromMinutes(30));
        supervisor.State.ShouldBe(HostState.Stopped);
    }

    private ProcessSupervisor Create() =>
        new("script-host", _settings, _launcher, token => new HostProcessStart("script-host", "/x/Watchpoint.ScriptHost", ["--pipe", "endpoint"], new Dictionary<string, string> { ["TOKEN"] = token }, new HostResourceLimits(2048)), _time);

    private static List<HostTimelineEvent> Record(ProcessSupervisor supervisor)
    {
        var events = new List<HostTimelineEvent>();
        supervisor.Changed += (_, e) => events.Add(e.Event);
        return events;
    }

    private sealed class FakeLauncher : IHostProcessLauncher
    {
        public List<FakeProcess> Started { get; } = [];

        public ISupervisedHostProcess Launch(HostProcessStart start)
        {
            var process = new FakeProcess(start);
            Started.Add(process);
            return process;
        }
    }

    private sealed class FakeProcess(HostProcessStart start) : ISupervisedHostProcess
    {
        private readonly TaskCompletionSource<int> _exited = new();

        public HostProcessStart Start { get; } = start;

        public bool Killed { get; private set; }

        public Task<int> Exited => _exited.Task;

        public IReadOnlyList<string> StderrTail => ["last line"];

        public string? ExitReason => null;

        public void Exit(int code) => _exited.TrySetResult(code);

        public void Kill()
        {
            Killed = true;
            _exited.TrySetResult(-1);
        }

        public void Dispose()
        {
            // Nothing to release.
        }
    }
}
