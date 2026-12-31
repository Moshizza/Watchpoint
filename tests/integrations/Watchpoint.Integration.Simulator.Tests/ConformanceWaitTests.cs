using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Testing;
using Watchpoint.Kernel.Testing;
using Xunit;

namespace Watchpoint.Integration.Simulator.Tests;

/// <summary>How the conformance suite waits for the health of a connector (INT §12, #900).</summary>
public sealed class ConformanceWaitTests
{
    [Fact]
    public async Task INT_U_048_The_suite_waits_for_the_instance_it_started_and_looks_once()
    {
        using var context = new Testing.Fakes.TestConnectorContext(JsonSerializer.SerializeToElement(new { }), TestTime.CreateProvider());

        // What ends the wait is what is judged: the connector may go on meanwhile.
        var looks = 0;
        await Suite.WaitAsync(context, _ => ++looks == 1);

        // An earlier instance was connected; the next one is not yet.
        context.Health.Report(ConnectionStatus.Connecting);
        context.Health.Report(ConnectionStatus.Connected);
        var earlier = context.Health.History.Count;
        var waiting = Suite.WaitConnectedAsync(context, earlier);
        waiting.IsCompleted.ShouldBeFalse();
        context.Health.Report(ConnectionStatus.Connecting);
        context.Health.Report(ConnectionStatus.Connected);
        await waiting;
    }

    private abstract class Suite : ConnectorConformanceTests<SimulatorConnector>
    {
        public static Task WaitAsync(Testing.Fakes.TestConnectorContext context, Func<Testing.Fakes.TestConnectionHealth, bool> condition) => WaitForHealthAsync(context, condition, "wait");

        public static Task WaitConnectedAsync(Testing.Fakes.TestConnectorContext context, int earlier) => WaitForConnectedAsync(context, earlier);
    }
}
