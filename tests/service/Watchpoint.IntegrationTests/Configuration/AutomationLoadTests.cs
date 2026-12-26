using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

/// <summary>A measurement, so it runs alone, after the parallel tests.</summary>
[Trait("layer", "I")]
[Trait("spec", "AUT")]
[Collection(SerialTiming.Name)]
public sealed class AutomationLoadTests(PostgresContainerFixture postgres)
{
    [Fact]
    public Task AUT_I_008_Fifty_automations_start_a_thousand_times_a_minute_and_the_partitions_keep_their_budget() => new ModuleConfigIntegrationTests(postgres).AutomationsUnderLoadAsync();
}

public sealed partial class ModuleConfigIntegrationTests
{
    /// <summary>
    /// Fifty doors, each with an automation of its own for a forced door, and one more that looks at the position of all of them; a thousand forced doors a minute for half a minute,
    /// among 200 other observations a second that the triggers look at.
    /// </summary>
    internal async Task AutomationsUnderLoadAsync()
    {
        const int doors = 50, starts = 500, others = 12;
        await using var node = await StartAsync("aut008", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var robot = Guid.CreateVersion7();

        // A connection that is there and does not run: it takes the commands, and nothing outside slows the measurement.
        var connection = (await node.Connections.CreateAsync(ConnectionIntegrationTests.Relay(node, "Relay-Pa55word-2026", startNow: false), new(null, "test"), Ct)).Value;
        var server = ServerId.New();
        List<DeviceId> ids = [.. Enumerable.Range(0, doors).Select(_ => DeviceId.New())];
        (await node.Services.GetRequiredService<IRegistryWriter>().ApplyAsync(new RegistryChangeBatch(
        [
            new RegistryChange.UpsertServer(new Server(server, new TypeRef(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value), connection, null, "srv-1", null, "Server", node.Root, [],
                new Dictionary<string, WpValue>(), true, false, 0)),
            .. ids.Select((id, i) => new RegistryChange.UpsertDevice(new Device(id, new TypeRef(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value), server, null, $"door-{i}", null, $"Door {i}",
                node.Root, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, default, 0))),
        ]), new Watchpoint.Registry.Contracts.ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();
        await PublishAsync(node, admin,
            ("identity.user", robot, EntryOperation.Create, """{"login":"door-robot","displayName":"Door robot","kind":"script","authSource":"none"}"""),
            ("rights.grants", robot, EntryOperation.Create, """{"grants":[{"permission":"commands.doorMode.setMode","scope":{"everything":true}},{"permission":"operate.devices.view","scope":{"everything":true}}]}"""));
        await PublishAsync(node, admin, [.. ids.Select((id, i) => ("automations.automation", Guid.CreateVersion7(), EntryOperation.Create, (string?)$$$"""
            {"key":"forced-{{{i}}}","name":{"default":"Forced {{{i}}}"},"identity":"{{{robot}}}","trigger":{"kind":"event","events":["doorPosition.forced"],"scope":{"devices":["{{{id.Value}}}"]},
              "condition":"device.name != 'nobody'"},"concurrency":{"policy":"parallel"},"variables":[{"name":"note","type":"string","initial":""}],
             "nodes":[{"id":"note","type":"setVariable","variable":"note","value":"trigger.deviceName + ' forced'"},
              {"id":"open","type":"command","target":{"deviceId":"{{trigger.device}}"},"command":"doorMode.setMode","arguments":{"mode":"unlocked"},"await":"accepted","reason":"load"}],
             "edges":[{"from":"note","to":"open"}]}
            """)),
            ("automations.automation", Guid.CreateVersion7(), EntryOperation.Create, $$$"""
            {"key":"opened","name":{"default":"Opened"},"identity":"{{{robot}}}","trigger":{"kind":"property","scope":{"types":["ac.door"]},"condition":"device.doorPosition.position == 'open' && device.overall == 'never'"},
             "concurrency":{"policy":"parallel"},"nodes":[{"id":"done","type":"end"}]}
            """)]);

        ConcurrentQueue<double> took = [];
        using var listener = new MeterListener { InstrumentPublished = (i, l) => { if (i.Name == "watchpoint.pipeline.subscriber.duration") { l.EnableMeasurementEvents(i); } } };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag is { Key: "subscriber", Value: "automations" })
                {
                    took.Enqueue(value);
                }
            }
        });
        listener.Start();

        var ingest = node.Services.GetRequiredService<IObservationIngest>();
        Observation Of(DeviceId door, string? position) => position is null
            ? new() { Id = Guid.CreateVersion7(), Kind = ObservationKind.Event, Device = door, Event = EventPath.FromTrusted("doorPosition.forced"), Connection = connection }
            : new() { Id = Guid.CreateVersion7(), Kind = ObservationKind.Property, Device = door, Property = PropertyPath.FromTrusted("doorPosition.position"), Value = WpValue.Enum(position), Connection = connection };
        using (var pace = new PeriodicTimer(TimeSpan.FromMilliseconds(60)))
        {
            for (var i = 0; i < starts; i++)
            {
                await pace.WaitForNextTickAsync(Ct);
                Observation[] batch = [Of(ids[i % doors], null), .. Enumerable.Range(0, others).Select(k => Of(ids[((i * others) + k) % doors], (i / 5) % 2 == 0 ? "open" : "closed"))];
                var taken = await ingest.IngestAsync(batch, Ct);
                taken.Rejected.ShouldBeEmpty();
            }
        }

        // Every start ran, once, and none was left out.
        await Eventually.UntilAsync(async () => await node.ScalarAsync<long>("SELECT count(*) FROM wp_automations.runs WHERE finished_at IS NOT NULL", Ct) >= starts, TimeSpan.FromSeconds(60),
            "all runs ended", ct: Ct);
        (await node.ScalarAsync<string>("SELECT string_agg(status || ' ' || n, ', ') FROM (SELECT status::text, count(*) n FROM wp_automations.runs GROUP BY status) s", Ct)).ShouldBe($"Succeeded {starts}", node.Problems());
        async Task<double> LatencyAsync(double share) => await node.ScalarAsync<double>(string.Create(CultureInfo.InvariantCulture,
            $"SELECT percentile_cont({share}) WITHIN GROUP (ORDER BY extract(epoch FROM s.completed_at - r.requested_at) * 1000)::float8 FROM wp_automations.run_steps s JOIN wp_automations.runs r ON r.id = s.run_id WHERE s.step = 'open'"), Ct);
        var sorted = took.Order().ToList();
        var (half, most, worst) = (sorted[sorted.Count / 2], sorted[(int)(sorted.Count * 0.99)], sorted[^1]);
        var (middle, late) = (await LatencyAsync(0.5), await LatencyAsync(0.95));
        var figures = string.Create(CultureInfo.InvariantCulture,
            $"AUT-I-008: {sorted.Count} calls of the triggers, half within {half:0.00} ms, 99 % within {most:0.00} ms, longest {worst:0.0} ms; from the event to the accepted command half within {middle:0} ms, 95 % within {late:0} ms.");
        TestContext.Current.TestOutputHelper?.WriteLine(figures);

        // The targets hold on a developer machine; a shared CI runner has its own limits.
        if (most >= 5)
        {
            TestContext.Current.AddWarning("Over the budget of a subscriber (PIP §7.3). " + figures);
        }

        TimeSpan.FromMilliseconds(most).ShouldBeLessThan(TimingLimits.For(TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(25)), figures);
        TimeSpan.FromMilliseconds(late).ShouldBeLessThan(TimingLimits.For(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)), figures);
    }
}
