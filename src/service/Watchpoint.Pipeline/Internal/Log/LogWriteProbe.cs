using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Log;

/// <summary>
/// Finds out whether the event log writes when nobody else does (spec PIP §7.3, #1014): it sends a mark (§5.4) to the log when that took nothing for
/// <see cref="Interval"/> from any node, and to every other stream that has not taken what was sent to it. Only a message that is taken proves it: a server whose disk is
/// full still answers questions.
/// </summary>
internal sealed class LogWriteProbe(ILogBroker broker, PipelineMetrics metrics, PipelineOptions options, TimeProvider time)
{
    /// <summary>How often it looks.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private readonly LogNaming _naming = new(options);
    private readonly string _log = new LogNaming(options).StreamName(LogStream.Log);
    private long _last = long.MaxValue;

    /// <summary>Looks again and again until cancelled.</summary>
    /// <param name="ct">Ends it.</param>
    public async Task RunAsync(CancellationToken ct)
    {
        var wait = Interval;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(wait, time, ct).ConfigureAwait(false);
                wait = await LookAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>The end of a stream as its leader knows it: with more in the log than before somebody writes, and this node need not.</summary>
    /// <param name="stream">The stream name.</param>
    /// <param name="last">Its last sequence.</param>
    public void Saw(string stream, long last)
    {
        if (stream == _log && last > Interlocked.Exchange(ref _last, last))
        {
            metrics.Writes.Grows(stream);
        }
    }

    /// <summary>One look.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>How long until the next look.</returns>
    internal async Task<TimeSpan> LookAsync(CancellationToken ct)
    {
        // Asked once for both answers: a timer can end a moment early, and then only that moment is left and not a whole interval.
        var rest = Interval - metrics.Writes.QuietFor(_log);
        var quiet = rest <= TimeSpan.Zero;
        await Task.WhenAll(metrics.Writes.Waiting.Union(quiet ? [_log] : [], StringComparer.Ordinal).Select(stream => TryAsync(stream, ct))).ConfigureAwait(false);
        return quiet ? Interval : rest;
    }

    private async Task TryAsync(string stream, CancellationToken ct)
    {
        metrics.Writes.Tries(stream);
        try
        {
            using var attempt = new Deadline(options.AttemptTimeout, time, ct);
            await broker.PublishAsync(new BrokerMessage(stream, _naming.MarkSubject(stream)!, Guid.CreateVersion7().ToString("D"), [], []), attempt.Token).ConfigureAwait(false);
            metrics.Writes.Takes(stream);
        }
#pragma warning disable CA1031 // Whatever it is, the stream did not take it: that is what was asked. The next look asks again.
        catch (Exception) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
        }
    }
}
