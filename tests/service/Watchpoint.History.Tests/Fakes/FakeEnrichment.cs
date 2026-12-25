using Watchpoint.History.Internal;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.History.Tests.Fakes;

/// <summary>Enrichment from dictionaries.</summary>
internal sealed class FakeEnrichment : IHistoryEnrichment
{
    public Dictionary<DeviceId, HistorySource> Devices { get; } = [];

    public Dictionary<ServerId, HistorySource> Servers { get; } = [];

    public HistorySource? ForDevice(DeviceId device) => Devices.GetValueOrDefault(device);

    public HistorySource? ForServer(ServerId server) => Servers.GetValueOrDefault(server);
}

/// <summary>The registry of a cluster node; a test says what a comparison finds.</summary>
internal sealed class FakeRegistryCatchUp : Watchpoint.Registry.Contracts.IRegistryCatchUp
{
    public bool HasOtherNodes { get; set; }

    public Func<Task> Compare { get; set; } = () => Task.CompletedTask;

    public Task CatchUpAsync(CancellationToken ct) => Compare();
}
