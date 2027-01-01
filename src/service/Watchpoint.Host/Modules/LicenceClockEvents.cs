using System.Globalization;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>Publishes a change of the system clock of this server as a system event (spec LIC §7.6).</summary>
internal sealed class LicenceClockEvents(ISystemEventPublisher events, string node) : ILicenceClockEvents
{
    public const string EventKind = "licence.clockChanged";

    public static readonly SystemEventDefinition Definition = SystemEventDefinition.Create(EventKind, Severity.Warning, [],
        ("node", "string"), ("before", "string"), ("after", "string"), ("seconds", "integer"), ("atStart", "boolean"), ("more", "integer")).About("node");

    public Task PublishAsync(SystemClockChange change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        return events.PublishAsync(EventKind, new Dictionary<string, WpValue>
        {
            ["node"] = WpValue.String(node),
            ["before"] = WpValue.String(change.Before.ToString("O", CultureInfo.InvariantCulture)),
            ["after"] = WpValue.String(change.After.ToString("O", CultureInfo.InvariantCulture)),
            ["seconds"] = WpValue.Int((long)change.By.TotalSeconds),
            ["atStart"] = WpValue.Bool(change.AtStart),
            ["more"] = WpValue.Int(change.More),
        }, null, RecordOrigin.System, ct).AsTask();
    }
}
