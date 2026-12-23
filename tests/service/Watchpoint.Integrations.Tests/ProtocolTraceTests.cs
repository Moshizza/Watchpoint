using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Integration.Sdk.Logging;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Tests.Support;

namespace Watchpoint.Integrations.Tests;

/// <summary>The protocol trace of a connection (spec IRT §8, §10).</summary>
public sealed class ProtocolTraceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_U_071_Trace_takes_effect_on_a_running_connection_and_stops_at_its_end()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        var logger = h.Host.Created.Single().Context.Logging.CreateLogger("Vendor.Acme");
        logger.IsEnabled(LogLevel.Trace).ShouldBeFalse("no trace was started");

        (await h.Manager.SetProtocolTraceAsync(id, TimeSpan.FromMinutes(10), Ct)).IsSuccess.ShouldBeTrue();
        logger.IsEnabled(LogLevel.Trace).ShouldBeTrue("the running connector traces without a restart");
        logger.LogProtocolTrace(true, "SENT", "poll 1");

        h.Clock.Advance(TimeSpan.FromMinutes(10));
        logger.IsEnabled(LogLevel.Trace).ShouldBeFalse("the trace ended");

        // Started again, then stopped by hand.
        (await h.Manager.SetProtocolTraceAsync(id, TimeSpan.FromMinutes(10), Ct)).IsSuccess.ShouldBeTrue();
        logger.IsEnabled(LogLevel.Trace).ShouldBeTrue();
        (await h.Manager.SetProtocolTraceAsync(id, TimeSpan.Zero, Ct)).IsSuccess.ShouldBeTrue();
        logger.IsEnabled(LogLevel.Trace).ShouldBeFalse("stopped by hand");

        h.Host.Created.Count.ShouldBe(1, "the connector was never restarted");
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Connected);
    }
}
