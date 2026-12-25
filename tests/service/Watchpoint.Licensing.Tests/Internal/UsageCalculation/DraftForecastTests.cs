using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Tests.Internal.Activation;
using Watchpoint.Model.Documents;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.UsageCalculation;

public sealed class DraftForecastTests : IDisposable
{
    private readonly ImportHarness _node = new();

    public void Dispose() => _node.Dispose();

    [Fact]
    public async Task LIC_U_141_The_forecast_adds_the_drafts_enabled_devices_to_the_published_units()
    {
        var registry = new FakeRegistryReader();
        var classes = new FakeLicenceClassResolver();
        var published = FakeRegistryReader.MakeDevice();
        registry.Devices.Add(published);
        classes.Classes[published.Type] = LicenceClass.Full;
        using var usage = new UsageCalculator(registry, classes, new FakeSessionRegistry(), new FakeMobileUserSightings(),
            new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), _node.Time);
        var forecast = new DraftForecast(registry, classes, usage, _node.Validator);
        DraftEntry Entry(EntryOperation operation, bool enabled) => new(Guid.CreateVersion7(),
            new ConfigObjectRef("registry.device", Guid.CreateVersion7()), operation, null,
            JsonSerializer.SerializeToElement(new { type = "ac.door@1.0.0", enabled }), _node.Time.GetUtcNow());

        var units = await forecast.ComputeAsync(
            [Entry(EntryOperation.Create, true), Entry(EntryOperation.Create, true), Entry(EntryOperation.Create, false),
                new DraftEntry(Guid.CreateVersion7(), new ConfigObjectRef("registry.device", published.Id.Value), EntryOperation.Delete, null, null,
                    _node.Time.GetUtcNow()),
                new DraftEntry(Guid.CreateVersion7(), new ConfigObjectRef("registry.location", Guid.CreateVersion7()), EntryOperation.Create,
                    null, null, _node.Time.GetUtcNow())],
            TestContext.Current.CancellationToken);

        (units.Current, units.Added, units.Projected).ShouldBe((1m, 1m, 2m));
    }
}
