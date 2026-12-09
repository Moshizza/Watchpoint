using Watchpoint.Events.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>
/// Publishes the system event <c>integrations.hostCrashLoop</c> (alarm-able, IHO §6.2) when an isolated host goes into crash
/// loop. Without the events module (tests composing fewer modules) nothing is published.
/// </summary>
/// <param name="publisher">The system event publisher, when the events module is loaded.</param>
/// <param name="cooldown">The crash loop cooldown (<c>Hosts:CrashLoop:Cooldown</c>).</param>
/// <param name="logger">The logger.</param>
public sealed partial class HostCrashLoopEvents(Func<ISystemEventPublisher?> publisher, TimeSpan cooldown, ILogger<HostCrashLoopEvents> logger) : IHostObserver
{
    /// <summary>The kind of the event.</summary>
    public const string Kind = "integrations.hostCrashLoop";

    /// <inheritdoc />
    public void OnHostEvent(string hostId, string groupKey, HostState state, HostTimelineEvent timelineEvent)
    {
        ArgumentNullException.ThrowIfNull(timelineEvent);
        if (timelineEvent.Kind != "crashLoop" || publisher() is not { } events)
        {
            return;
        }

        var payload = new Dictionary<string, WpValue>(StringComparer.Ordinal)
        {
            ["host"] = WpValue.String(hostId),
            ["group"] = WpValue.String(groupKey),
            ["cooldownSeconds"] = WpValue.Int((long)cooldown.TotalSeconds),
        };

        // Observers must not block the supervisor: the event is published in the background.
        _ = PublishAsync(events, hostId, payload);
    }

    private async Task PublishAsync(ISystemEventPublisher events, string hostId, Dictionary<string, WpValue> payload)
    {
        try
        {
            await events.PublishAsync(Kind, payload, null, RecordOrigin.System, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            NotPublished(logger, hostId, Kind, ex);
        }
    }

    [LoggerMessage(EventId = 1969, Level = LogLevel.Warning, Message = "Host {HostId}: system event {Kind} not published")]
    private static partial void NotPublished(ILogger logger, string hostId, string kind, Exception exception);
}
