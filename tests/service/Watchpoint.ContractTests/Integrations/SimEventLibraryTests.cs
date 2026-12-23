using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integration.Simulator.Engine.Behaviours;
using Watchpoint.Integration.Simulator.Mapping;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Model.Internal;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

public sealed class SimEventLibraryTests
{
    [Fact]
    public void SIM_U_036_Emitted_events_and_payloads_match_the_type_library()
    {
        var reader = DocumentReaderFactory.FromEmbeddedSchemas();
        StandardLibraryLoader.Load(reader, NullLogger.Instance).TryGetValue(out var library, out var loadError)
            .ShouldBeTrue(loadError?.MessageKey);
        using var catalog = new TypeCatalog(library!, null, reader, NullLogger<TypeCatalog>.Instance, TimeProvider.System, new ModelMetrics());
        var validator = new ValueValidator();

        var site = new SimulatedSite(new SimulatorSettings(Profile: SiteProfile.Office, Activity: SiteActivity.Stress));
        var events = new List<SimEventRecord>();
        site.EventEmitted += events.Add;
        var time = TestTime.CreateProvider();

        // Random activity: one simulated hour of the stress profile.
        for (int i = 0; i < 3600; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            site.Tick(TimeSpan.FromSeconds(1), time.GetUtcNow());
        }

        // Events that only commands and their timers emit.
        var now = time.GetUtcNow();
        var noArgs = new Dictionary<string, object?>();
        var area = site.GetDeviceState("area-001")!;
        var zone = site.GetDeviceState("zone-001-01")!;
        zone.Properties["zoneInput.state"] = "active";
        area.ExecuteCommand("armable.arm", noArgs, now, site).Success.ShouldBeFalse();
        foreach (var device in site.Inventory.Devices.Where(d => d.TypeId == "intrusion.zone"))
        {
            site.GetDeviceState(device.NativeId)!.ExecuteCommand("bypassable.bypass", noArgs, now, site).Success.ShouldBeTrue();
        }

        area.ExecuteCommand("armable.arm", noArgs, now, site).Success.ShouldBeTrue();
        area.Tick(TimeSpan.FromSeconds(31), now, ActivityRates.ForActivity(SiteActivity.Calm), 1.0, site, randomEnabled: false);
        area.ExecuteCommand("armable.disarm", noArgs, now, site).Success.ShouldBeTrue();
        site.GetDeviceState("door-0001")!.ExecuteCommand("openable.open", noArgs, now, site).Success.ShouldBeTrue();

        // A new event must show up here, so that this test validates it too.
        events.Select(e => e.Event).Distinct().Order(StringComparer.Ordinal).ShouldBe(
        [
            "accessEvents.denied",
            "accessEvents.granted",
            "armable.armFailed",
            "armable.armed",
            "armable.disarmed",
            "doorPosition.forced",
            "doorPosition.heldOpen",
            "openable.opened",
            "zoneInput.activated",
            "zoneInput.restored",
        ]);

        var typeIds = site.Inventory.Devices.ToDictionary(d => d.NativeId, d => d.TypeId);
        var failures = new List<string>();
        foreach (var record in events)
        {
            var type = catalog.GetLatest(TypeId.FromTrusted(typeIds[record.Device]), 1).Value;
            if (!type.Events.TryGetValue(EventPath.FromTrusted(record.Event), out var definition))
            {
                failures.Add($"{type.Ref.Id.Value} has no event {record.Event}");
                continue;
            }

            // Embedded mode maps the payload's objects; remote mode maps the JSON that wpsim sends.
            var remote = JsonSerializer.SerializeToElement(record.Payload).EnumerateObject()
                .ToDictionary(p => p.Name, p => SimMapping.ToWpValue(p.Value));
            foreach (var payload in new IReadOnlyDictionary<string, WpValue>[] { SimMapping.ToWpValueDict(record.Payload), remote })
            {
                var result = validator.ValidatePayload(definition, payload);
                if (!result.IsSuccess)
                {
                    failures.Add($"{record.Event}: {result.Error!.MessageKey} {string.Join(", ", result.Error.FieldErrors.Select(f => $"{f.Path} {f.Code.Value}"))}");
                }
            }
        }

        failures.Distinct().ShouldBeEmpty();
    }
}
