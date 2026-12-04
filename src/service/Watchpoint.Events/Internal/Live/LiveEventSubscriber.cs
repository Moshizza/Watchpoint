using Microsoft.Extensions.Logging;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Internal.Live;

/// <summary>
/// Feeds the live topic from partition records (spec EVT §8): a partition subscriber after state, health derivation and commands.
/// Replayed records are not delivered (a subscriber gets its snapshot from history).
/// </summary>
internal sealed class LiveEventSubscriber(RecordProjector projector, EventsTopic topic, ILogger<LiveEventSubscriber> logger) : IPartitionSubscriber
{
    public int Order => 400;

    public string Name => "events.live";

    public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records)
    {
        if (context.IsRecovering)
        {
            return;
        }

        foreach (var record in records)
        {
            if (!RecordProjector.IsJournalKind(record.Envelope.Kind))
            {
                continue;
            }

            try
            {
                if (projector.Project(record) is { } e)
                {
                    topic.Publish(e);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
            {
                EventsLog.ProjectionFailed(logger, ex, record.Envelope.Id, record.Envelope.Kind);
            }
        }
    }
}
