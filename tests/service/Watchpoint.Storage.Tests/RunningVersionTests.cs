using Microsoft.Extensions.Hosting;
using Shouldly;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Internal;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Time;
using Xunit;
using static Watchpoint.Storage.Tests.StorageTestHost;

namespace Watchpoint.Storage.Tests;

[Trait("layer", "U")]
[Trait("spec", "STO")]
public sealed class RunningVersionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task STO_U_040_A_node_says_that_it_runs_and_stops_when_the_database_went_on_without_it()
    {
        using var logs = new LogCollector();
        var clock = new TestClock();
        var provider = new FakeStorageProvider();
        provider.Versions.Database = new Version(1, 3);
        using var lifetime = new Lifetime();
        using var service = new RunningVersion(Holder(Settings(), true, provider), new StorageProgram(Guid.NewGuid(), "node-1", new Version(1, 2)), clock,
            Logger<RunningVersion>(logs), lifetime);

        (await service.BeatAsync(Ct)).ShouldBeTrue("one minor version newer");
        provider.Versions.Fails = new TimeoutException("no answer");
        (await service.BeatAsync(Ct)).ShouldBeTrue("a database that does not answer has a rule of its own");
        logs.WithEventId(1229).ShouldHaveSingleItem();
        provider.Versions.Fails = null;

        await service.StartAsync(Ct);
        lifetime.Start();
        await clock.WaitForTimersAsync(1, Ct);
        provider.Versions.Database = new Version(1, 4);
        clock.Advance(RunningVersion.Interval);
        await lifetime.Stopped.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        logs.WithEventId(1227).ShouldHaveSingleItem();
        await service.StopAsync(Ct);
        provider.Events.ShouldBe(["beat", "beat", "beat", "leave"]);
    }

    [Fact]
    public async Task STO_U_040_Without_a_host_it_says_so_from_the_first_minute_on_and_stops_nothing()
    {
        using var logs = new LogCollector();
        var clock = new TestClock();
        var provider = new FakeStorageProvider();
        provider.Versions.Database = new Version(1, 4);
        using var service = new RunningVersion(Holder(Settings(), true, provider), new StorageProgram(Guid.NewGuid(), "node-1", new Version(1, 2)), clock,
            Logger<RunningVersion>(logs));

        await service.StartAsync(Ct);
        await clock.WaitForTimersAsync(1, Ct);
        clock.Advance(RunningVersion.Interval);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await service.StopAsync(Ct);

        logs.WithEventId(1227).ShouldHaveSingleItem();
        provider.Events.ShouldBe(["beat", "leave"]);
    }

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken ApplicationStarted => _started.Token;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public Task Stopped => _stopped.Task;

        public void Start() => _started.Cancel();

        public void StopApplication() => _stopped.TrySetResult();

        public void Dispose() => _started.Dispose();
    }
}
