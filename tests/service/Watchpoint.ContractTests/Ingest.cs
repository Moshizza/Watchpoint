using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.ContractTests;

/// <summary>Observations through the real ingest, and waiting for STA to apply them.</summary>
internal static class Ingest
{
    public static Observation Observe(DeviceId device, ConnectionId connection, PropertyPath path, WpValue value) => new()
    {
        Id = Guid.CreateVersion7(),
        Kind = ObservationKind.Property,
        Device = device,
        Property = path,
        Value = value,
        Connection = connection,
    };

    public static async Task IngestAsync(ContractNode node, IReadOnlyList<Observation> observations)
    {
        foreach (var batch in observations.Chunk(IngestLimits.MaxBatchSize))
        {
            var result = await node.Get<IObservationIngest>().IngestAsync(batch, TestContext.Current.CancellationToken);
            result.Rejected.ShouldBeEmpty(string.Join(", ", result.Rejected.Take(3).Select(r => r.Error.Code.Value)));
        }
    }

    public static async Task<long> WaitAppliedAsync(ContractNode node)
    {
        var last = await node.Get<IEventLogReader>().GetLastSequenceAsync(TestContext.Current.CancellationToken);
        await Eventually.UntilAsync(() => node.Get<IStateReader>().CurrentSequence >= last, TestTimeouts.Container, "STA applied every record", ct: TestContext.Current.CancellationToken);
        return last;
    }
}
