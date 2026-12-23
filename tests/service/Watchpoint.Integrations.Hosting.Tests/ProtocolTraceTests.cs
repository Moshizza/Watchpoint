using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>The protocol trace of an instance in a host process (IRT §8, IHO §5.3); remote hosts: <see cref="RemoteLinkTests"/>.</summary>
public sealed class ProtocolTraceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_U_072_Trace_of_a_running_isolated_instance_starts_and_stops_without_a_restart()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe, time: time);
        await using var proxy = harness.Connector();
        using var node = HostHarness.Context(time: time);
        (await proxy.InitializeAsync(node, Ct)).IsSuccess.ShouldBeTrue();
        await proxy.StartAsync(Ct);
        var logger = probe.Context!.Logging.CreateLogger("Vendor.Test");
        logger.IsEnabled(LogLevel.Trace).ShouldBeFalse();

        proxy.SetProtocolTrace(time.GetUtcNow() + TimeSpan.FromMinutes(10));
        await UntilAsync(() => logger.IsEnabled(LogLevel.Trace));
        proxy.SetProtocolTrace(null);
        await UntilAsync(() => !logger.IsEnabled(LogLevel.Trace));

        // Ends by itself, in the host, without another message.
        proxy.SetProtocolTrace(time.GetUtcNow() + TimeSpan.FromMinutes(10));
        await UntilAsync(() => logger.IsEnabled(LogLevel.Trace));
        time.Advance(TimeSpan.FromMinutes(10));
        logger.IsEnabled(LogLevel.Trace).ShouldBeFalse();
        probe.StartCount.ShouldBe(1);
        harness.Launcher.Launches.Count.ShouldBe(1);
    }

    [Fact]
    public async Task IRT_U_072_Trace_changed_while_the_instance_is_created_or_its_host_restarts_is_not_lost()
    {
        var initializing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = new System.Collections.Concurrent.ConcurrentQueue<ProbeConnector>();
        await using var harness = await HostHarness.StartAsync(_ =>
        {
            var probe = new SlowConnector(initializing, release.Task);
            probes.Enqueue(probe);
            return probe;
        });
        await using var proxy = harness.Connector();
        using var node = HostHarness.Context();
        var initialize = proxy.InitializeAsync(node, Ct).AsTask();
        await initializing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        proxy.SetProtocolTrace(DateTimeOffset.UtcNow.AddMinutes(10));
        release.SetResult();
        (await initialize).IsSuccess.ShouldBeTrue();
        await proxy.StartAsync(Ct);
        await UntilAsync(() => IsTracing(probes.First().Context));

        harness.Launcher.Hosts.First().Kill();
        await UntilAsync(() => probes.Count == 2 && IsTracing(probes.Last().Context));

        static bool IsTracing(IConnectorContext? context) => context?.Logging.CreateLogger("x").IsEnabled(LogLevel.Trace) == true;
    }

    /// <summary>Says that its initialization began, then waits until it may go on.</summary>
    private sealed class SlowConnector(TaskCompletionSource initializing, Task release) : ProbeConnector
    {
        public override async ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
        {
            initializing.TrySetResult();
            await release.WaitAsync(ct);
            return await base.InitializeAsync(context, ct);
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(until, "the condition did not become true in time");
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, Ct);
        }
    }
}
