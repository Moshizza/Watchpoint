using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using Watchpoint.Audit.Contracts;
using Watchpoint.Host;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>The first part of a stop: nothing new begins, and what runs outside ends within half of the time (spec HST §5.3).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "U")]
[Trait("spec", "HST")]
public sealed class OutsideWorkTests : IDisposable
{
    private readonly TestClock _clock = new();
    private readonly LogCollector _logs = new();
    private readonly LoggerFactory _loggers;
    private readonly List<string> _steps = [];

    public OutsideWorkTests() => _loggers = new LoggerFactory([_logs]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _loggers.Dispose();
        _logs.Dispose();
    }

    [Fact]
    public async Task HST_U_079_Nothing_new_begins_anywhere_before_the_first_ends_and_none_holds_up_the_others()
    {
        var hangs = new Work("Hangs", _steps, _ => new TaskCompletionSource().Task);
        var fails = new Work("Fails", _steps, _ => throw new InvalidOperationException("x"));
        var refuses = new Work("Refuses", _steps, _ => Task.CompletedTask, begins: () => throw new InvalidOperationException("x"));
        var good = new Work("Good", _steps, _ => Task.CompletedTask);
        var after = new Work("After", _steps, _ => Task.CompletedTask);

        var stopping = Orchestrator([hangs, fails, refuses, good], after).StoppingAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => Tasks(HostingLog.ShutdownTaskCompleted).Contains("Good"), because: "it does not wait for the others", ct: Ct);
        _steps[..4].ShouldBe(["Hangs begins nothing", "Fails begins nothing", "Refuses begins nothing", "Good begins nothing"]);
        _steps.ShouldNotContain("After ends");

        // Half of the 20 s, then the rest of the stop.
        _clock.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromMilliseconds(1));
        stopping.IsCompleted.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await stopping.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        _steps[^1].ShouldBe("After ends");
        Tasks(HostingLog.ShutdownTaskAbandoned).ShouldBe(["Hangs"]);
        Tasks(HostingLog.ShutdownTaskFailed).ShouldBe(["Refuses", "Fails"]);
        Tasks(HostingLog.ShutdownTaskCompleted).ShouldBe(["Refuses", "Good", "OutsideWork", "After"], ignoreOrder: true);
    }

    [Fact]
    public async Task HST_U_080_A_host_that_ends_the_stop_itself_waits_for_nothing_and_leaves_no_task_out()
    {
        using var over = new CancellationTokenSource();
        var hangs = new Work("Hangs", _steps, _ => new TaskCompletionSource().Task);
        var after = new Work("After", _steps, _ => Task.CompletedTask);

        var stopping = Orchestrator([hangs], after).StoppingAsync(over.Token);
        await Eventually.UntilAsync(() => _steps.Contains("Hangs ends"), because: "it is under way", ct: Ct);
        await over.CancelAsync();

        await stopping.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        _steps[^1].ShouldBe("After ends");
    }

    [Theory]
    [InlineData("PT19S", false)]
    [InlineData("PT20S", true)]
    [InlineData("PT5M", true)]
    [InlineData("PT5M1S", false)]
    public void HST_U_081_A_time_for_the_stop_that_cannot_hold_is_refused(string timeout, bool good)
    {
        var settings = new NodeSettings { Shutdown = new ShutdownSection { Timeout = timeout } };
        settings.Validate(new ValidationContext(settings)).Any(r => r.ErrorMessage!.Contains("Shutdown:Timeout", StringComparison.Ordinal)).ShouldBe(!good);
    }

    [Fact]
    public void HST_U_082_The_host_waits_for_the_shutdown_tasks_the_audit_and_the_services_after_them()
    {
        // systemd waits 90 s of its own accord: enough for the default.
        Program.WholeStop(new NodeSettings().Shutdown, new AuditSettings().ShutdownTimeout).ShouldBe(TimeSpan.FromSeconds(50));
        Program.WholeStop(new ShutdownSection { Timeout = "PT5M" }, new AuditSettings().ShutdownTimeout).ShouldBe(TimeSpan.FromSeconds(320));
    }

    private StartupOrchestrator Orchestrator(IOutsideWork[] work, Work after)
    {
        var settings = Options.Create(new NodeSettings { Shutdown = new ShutdownSection { Timeout = "PT20S" } });
        return new StartupOrchestrator([], [new Last(after), new OutsideWorkShutdownTask(work, settings, _clock, _loggers.CreateLogger<OutsideWorkShutdownTask>())],
            new NodeReadiness(), new NoLifetime(), settings, _loggers.CreateLogger<StartupOrchestrator>(), _clock);
    }

    private List<object?> Tasks(EventId id) => [.. _logs.WithEventId(id.Id).Select(e => e.Properties["Task"])];

    private sealed class Work(string name, List<string> steps, Func<CancellationToken, Task> finish, Action? begins = null) : IOutsideWork
    {
        public string Name => name;

        public void BeginNothing()
        {
            Add("begins nothing");
            begins?.Invoke();
        }

        public Task FinishAsync(CancellationToken ct)
        {
            Add("ends");
            return finish(ct);
        }

        private void Add(string step)
        {
            lock (steps)
            {
                steps.Add(name + " " + step);
            }
        }
    }

    private sealed class Last(Work work) : IShutdownTask
    {
        public string Name => work.Name;

        public StartupPhase Phase => StartupPhase.Infrastructure;

        public Task ExecuteAsync(CancellationToken ct) => work.FinishAsync(ct);
    }

    private sealed class NoLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;

        public CancellationToken ApplicationStopping => default;

        public CancellationToken ApplicationStopped => default;

        public void StopApplication()
        {
        }
    }
}
