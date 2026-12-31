using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integration.Testing;
using Watchpoint.Kernel.Results;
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

    [Fact]
    public async Task INT_U_055_The_suite_fails_a_connector_that_mixes_up_the_results_of_a_batch()
    {
        var failure = (await Record.ExceptionAsync(new MixedUp().INT_C_020_Batch_commands_return_ordered_results)).ShouldNotBeNull();
        failure.Message.ShouldContain("in the order of the commands");
    }

    [Fact]
    public async Task INT_U_056_The_suite_fails_a_connector_that_gives_neither_polled_devices_nor_a_reason()
    {
        var failure = (await Record.ExceptionAsync(new MixedUp().INT_C_036_A_device_that_is_switched_off_is_not_polled_any_more)).ShouldNotBeNull();
        failure.Message.ShouldContain("DoesNotPoll");
    }

    /// <summary>The suite over a simulator that answers a batch from the last command to the first.</summary>
    private sealed class MixedUp : ConnectorConformanceTests<Reversed>
    {
        protected override IVendorSimulator CreateSimulator() => new SimulatorVendorSimulator(new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 5, Activity: SiteActivity.Calm));

        protected override JsonElement CreateSettings(IVendorSimulator sim) =>
            JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["mode"] = "embedded", ["profile"] = "custom", ["doors"] = 5, ["activity"] = "calm" });

        protected override IReadOnlyDictionary<string, string> CreateSecrets(IVendorSimulator sim) => new Dictionary<string, string>();
    }

    private sealed class Reversed : IConnector, IBatchCommandExecutor
    {
        private readonly SimulatorConnector _inner = new(null);

        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct) => _inner.InitializeAsync(context, ct);

        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => _inner.TestAsync(ct);

        public ValueTask StartAsync(CancellationToken ct) => _inner.StartAsync(ct);

        public ValueTask StopAsync(CancellationToken ct) => _inner.StopAsync(ct);

        public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => _inner.DescribeAsync(ct);

        public async ValueTask<IReadOnlyList<ConnectorCommandResult>> ExecuteBatchAsync(IReadOnlyList<ConnectorCommand> commands, CancellationToken ct) =>
            [.. (await _inner.ExecuteBatchAsync(commands, ct)).Reverse()];

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}
