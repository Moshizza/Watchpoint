using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>The journal entry about records lost with the event log (spec STA §8.4).</summary>
internal sealed class LostRecordsSystemEvent(ISystemEventPublisher publisher) : ILostRecordsReport
{
    public const string Kind = "eventLog.recordsLost";

    public ValueTask ReportAsync(string stream, long oldPosition, long newPosition, CancellationToken ct) => publisher.PublishAsync(
        Kind,
        new Dictionary<string, WpValue> { ["stream"] = WpValue.String(stream), ["oldPosition"] = WpValue.Int(oldPosition), ["newPosition"] = WpValue.Int(newPosition) },
        null,
        RecordOrigin.System,
        ct);
}
