using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Scripting.Internal.Triggers;

/// <summary>
/// Reads the log for the scripts that run on this node (SCR §8), from the moment the first one listens: what was before starts nothing. Nobody listens, so
/// nothing is read, on every node that does not hold the lease of the scripts.
/// </summary>
internal sealed class TriggerFollower(
    TriggerTable table, TriggerMatcher matcher, ILogConsumerFactory consumers, ILogRecordTypeRegistry registry, TimeProvider time, ILogger<TriggerFollower> logger,
    IEventLogIdentity? identity = null) : BackgroundService
{
    /// <summary>How often it looks for new records.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);

    /// <summary>How long it waits when the log did not answer.</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(5);

    private const int Batch = 500;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(FollowAsync(LogStream.Log, i => i.Log, stoppingToken), FollowAsync(LogStream.Sys, i => i.Sys, stoppingToken));

    private async Task FollowAsync(LogStream stream, Func<TriggerIndex, IReadOnlyList<string>> kindsOf, CancellationToken stop)
    {
        long? position = null;
        var generation = 0;
        while (!stop.IsCancellationRequested)
        {
            var changed = table.Changed;
            var kinds = kindsOf(table.Current);
            if (kinds.Count == 0)
            {
                // Whoever listens next begins at what is the end then.
                if (position is not null)
                {
                    position = null;
                    ScriptingLog.ListensNoMore(logger, stream.ToString());
                }

                await changed.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }

            using var other = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var watch = WatchAsync(changed, kinds, kindsOf, other);
            try
            {
                // Replaced while it did not follow: its position is one of the earlier stream.
                if (identity is not null && position is not null && identity.Generation(stream) is var now && now != generation)
                {
                    generation = now;
                    position = identity.ResumeFrom(stream) - 1;
                }

                await foreach (var batch in consumers.FollowAsync(stream, kinds, position + 1, Batch, Poll, other.Token).ConfigureAwait(false))
                {
                    if (position is null)
                    {
                        ScriptingLog.Listening(logger, stream.ToString(), batch.Position);
                    }

                    foreach (var record in batch.Records.Where(registry.CanRead))
                    {
                        await MatchAsync(record, stop).ConfigureAwait(false);
                    }

                    position = batch.Position;
                    generation = batch.Generation;
                }
            }
            catch (OperationCanceledException) when (other.IsCancellationRequested)
            {
                // Other kinds are wanted, or the node stops.
            }
#pragma warning disable CA1031 // Whatever it is: a service that ends with an exception stops the node, and the alarms with it.
            catch (Exception ex) when (!stop.IsCancellationRequested)
#pragma warning restore CA1031
            {
                ScriptingLog.LogNotRead(logger, ex, stream.ToString());
                await Task.Delay(Retry, time, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally
            {
                await other.CancelAsync().ConfigureAwait(false);
                await watch.ConfigureAwait(false);
            }
        }
    }

    /// <summary>Ends the reading when other kinds of records are wanted.</summary>
    private async Task WatchAsync(Task changed, IReadOnlyList<string> kinds, Func<TriggerIndex, IReadOnlyList<string>> kindsOf, CancellationTokenSource reading)
    {
        while (!reading.IsCancellationRequested)
        {
            await changed.WaitAsync(reading.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            changed = table.Changed;
            if (!kindsOf(table.Current).SequenceEqual(kinds, StringComparer.Ordinal))
            {
                await reading.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>A record that cannot be read or matched is left out: it would fail again, and hold back what comes after it.</summary>
    private async Task MatchAsync(LogRecord record, CancellationToken ct)
    {
        try
        {
            await matcher.OnRecordAsync(record, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // See above.
        catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            ScriptingLog.RecordNotMatched(logger, ex, record.Envelope.Id, record.Envelope.Kind);
        }
    }
}
