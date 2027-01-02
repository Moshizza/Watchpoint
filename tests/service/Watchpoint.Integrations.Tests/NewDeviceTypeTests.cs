using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Connections;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

/// <summary>The first device of a type waits for its standard alarm rules (spec IRT §7.4).</summary>
public sealed class NewDeviceTypeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_U_216_What_the_first_device_of_a_type_reports_waits_until_the_type_is_ready()
    {
        var types = new Types();
        await using var h = new ConnectionHarness { NewTypes = types };
        var (connector, server) = await StartedAsync(h);
        var first = h.Registry.AddDevice(server, "d1");
        connector.Context.Sink.ReportEvent(new DeviceKey("root", "d1"), "doorPosition.forced");
        h.Registry.RaiseDevicesChanged(first);
        await Eventually.UntilAsync(() => types.Asked.Count == 1, because: "the type is new to the connection", ct: Ct);
        types.Asked.Single().Select(t => t.Value).ShouldBe(["ac.door"]);

        connector.Context.Sink.ReportEvent(new DeviceKey("root", "d1"), "doorPosition.heldOpen");
        await connector.Context.Sink.FlushAsync(Ct);
        h.Ingest.All.ShouldNotContain(o => o.Device == first.Id);

        types.Ready.SetResult();
        await SentAsync(h, () => h.Ingest.All.Count(o => o.Device == first.Id) == 2, "both events go on");

        // The next one of the type waits for nothing.
        var second = h.Registry.AddDevice(server, "d2");
        connector.Context.Sink.ReportEvent(new DeviceKey("root", "d2"), "doorPosition.forced");
        h.Registry.RaiseDevicesChanged(second);
        await SentAsync(h, () => h.Ingest.All.Any(o => o.Device == second.Id), "the type is known");
        types.Asked.Count.ShouldBe(1);
        h.Logs.WithEventId(1834).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IRT_U_217_A_type_that_does_not_get_ready_keeps_no_device_from_reporting(bool fails)
    {
        var types = new Types();
        await using var h = new ConnectionHarness { NewTypes = types };
        var (connector, server) = await StartedAsync(h);
        var device = h.Registry.AddDevice(server, "d1");
        connector.Context.Sink.ReportEvent(new DeviceKey("root", "d1"), "doorPosition.forced");
        h.Registry.RaiseDevicesChanged(device);
        await Eventually.UntilAsync(() => types.Asked.Count == 1, because: "the type is new to the connection", ct: Ct);

        if (fails)
        {
            types.Ready.SetException(new InvalidOperationException("no database"));
        }
        else
        {
            await Eventually.UntilAsync(() =>
            {
                // The wait begins a moment after the question.
                h.Clock.Advance(ConnectionRuntime.NewTypePatience);
                return h.Logs.WithEventId(1834).Any();
            }, because: "the wait has a limit", ct: Ct);
        }

        await SentAsync(h, () => h.Ingest.All.Any(o => o.Device == device.Id), "the event goes on");
        h.Logs.WithEventId(1834).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task IRT_U_218_A_device_imported_long_after_it_was_found_loses_nothing_while_its_type_gets_ready()
    {
        var types = new Types();
        await using var h = new ConnectionHarness { NewTypes = types };
        var (connector, server) = await StartedAsync(h);
        var key = new DeviceKey("root", "d1");
        connector.Context.Sink.ReportEvent(key, "doorPosition.forced");
        await h.AdvanceAsync(h.Options.UnknownDeviceHold);
        connector.Context.Sink.ReportEvent(key, "doorPosition.forced");

        var device = h.Registry.AddDevice(server, "d1");
        h.Registry.RaiseDevicesChanged(device);
        await Eventually.UntilAsync(() => types.Asked.Count == 1, because: "the type is new to the connection", ct: Ct);
        connector.Context.Sink.ReportEvent(key, "doorPosition.heldOpen");
        types.Ready.SetResult();

        await SentAsync(h, () => h.Ingest.All.Any(o => o.Device == device.Id), "the event since the import goes on");
        h.Ingest.All.Where(o => o.Device == device.Id).ShouldHaveSingleItem();
    }

    /// <summary>The sink sends by the clock.</summary>
    private static Task SentAsync(ConnectionHarness h, Func<bool> condition, string because) => Eventually.UntilAsync(() =>
    {
        h.Clock.Advance(TimeSpan.FromMilliseconds(50));
        return condition();
    }, because: because, ct: Ct);

    /// <summary>A connection that is connected and has read its map once.</summary>
    private static async Task<(FakeConnector Connector, Server Server)> StartedAsync(ConnectionHarness h)
    {
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        await Eventually.UntilAsync(() => h.Registry.Reconciled.Count == 1, because: "the first inventory is in", ct: Ct);
        await h.SettledAsync();
        return (h.Host.Created.Single(), server);
    }

    private sealed class Types : INewDeviceTypes
    {
        public List<IReadOnlyCollection<TypeId>> Asked { get; } = [];

        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PrepareAsync(IReadOnlyCollection<TypeId> types, CancellationToken ct)
        {
            Asked.Add(types);
            return Ready.Task;
        }
    }
}
