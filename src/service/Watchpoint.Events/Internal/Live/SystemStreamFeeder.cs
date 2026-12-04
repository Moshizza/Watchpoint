using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Internal.Live;

/// <summary>Feeds the live topic from the global system stream (<c>WP_SYS</c>): system events and notes without a device (spec EVT §8).</summary>
internal sealed class SystemStreamFeeder(
    ILogConsumerFactory consumers, ILogRecordTypeRegistry registry, RecordProjector projector, EventsTopic topic, ILogger<SystemStreamFeeder> logger) : BackgroundService
{
    private static readonly string[] _kinds = ["sysevent", "operator.note"];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var consumer = consumers.CreateDurable("events-live", LogStream.Sys, _kinds, new LogConsumerOptions(100, TimeSpan.FromSeconds(1)));
                await foreach (var batch in consumer.ReadBatchesAsync(stoppingToken).ConfigureAwait(false))
                {
                    foreach (var record in batch.Records.Where(registry.CanRead))
                    {
                        if (projector.Project(record, global: true) is { } e)
                        {
                            topic.Publish(e);
                        }
                    }

                    await batch.AckAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is PipelineException or InvalidOperationException)
            {
                EventsLog.FeedStopped(logger, ex);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
        }
    }
}
