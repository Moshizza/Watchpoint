using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Internal.Live;

/// <summary>
/// Feeds the live topic from the global system stream (<c>WP_SYS</c>): system events and notes without a device (spec EVT §8). Every node
/// follows the stream for its own clients, from the moment it starts: what is older comes with the snapshot from history.
/// </summary>
internal sealed class SystemStreamFeeder(
    ILogConsumerFactory consumers, ILogRecordTypeRegistry registry, RecordProjector projector, EventsTopic topic, TimeProvider time,
    ILogger<SystemStreamFeeder> logger, IEventLogIdentity? identity = null) : BackgroundService
{
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private static readonly string[] _kinds = ["sysevent", "operator.note"];
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(500);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long? position = null;
        var generation = identity?.Generation(LogStream.Sys) ?? 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Replaced while the follower was not running: its position is one of the earlier stream.
                if (identity is not null && identity.Generation(LogStream.Sys) is var now && now != generation)
                {
                    generation = now;
                    position = position is null ? null : identity.ResumeFrom(LogStream.Sys) - 1;
                }

                await foreach (var batch in consumers.FollowAsync(LogStream.Sys, _kinds, position + 1, 100, _pollInterval, stoppingToken).ConfigureAwait(false))
                {
                    foreach (var record in batch.Records.Where(registry.CanRead))
                    {
                        Publish(record);
                    }

                    position = batch.Position;
                    generation = batch.Generation;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is PipelineException or InvalidOperationException)
            {
                EventsLog.FeedStopped(logger, ex);
                await Task.Delay(RetryDelay, time, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>A record that cannot be projected is left out: it would fail again at every attempt and hold back the ones after it.</summary>
    private void Publish(LogRecord record)
    {
        try
        {
            if (projector.Project(record, global: true) is { } e)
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
