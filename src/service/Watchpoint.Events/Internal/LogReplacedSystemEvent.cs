using System.Globalization;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>The journal entry about a stream of the event log that was lost or restored (spec PIP §5.6).</summary>
internal sealed class LogReplacedSystemEvent(ISystemEventPublisher publisher) : ILogReplacedReport
{
    public const string Kind = "eventLog.replaced";

    public ValueTask ReportAsync(LogReplacement replacement, CancellationToken ct) => publisher.PublishAsync(
        Kind,
        new Dictionary<string, WpValue>
        {
            ["stream"] = WpValue.String(replacement.Stream),
            ["newestHad"] = Time(replacement.NewestHad),
            ["newestNow"] = Time(replacement.NewestNow),
        },
        null,
        RecordOrigin.System,
        ct);

    private static WpValue Time(DateTimeOffset? at) => WpValue.String(at?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) ?? "");
}
