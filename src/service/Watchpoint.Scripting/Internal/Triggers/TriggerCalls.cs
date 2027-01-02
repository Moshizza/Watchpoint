using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Triggers;

/// <summary>
/// Starts handlers for what happened, and never waits for one (SCR §8). A script has as many calls under way as its queue and its runs take; what comes
/// on top does not start it, is counted, and is told once a minute.
/// </summary>
internal sealed class TriggerCalls(IScriptHost host, ScriptingMetrics metrics, TimeProvider time, ILogger<TriggerCalls> logger)
{
    /// <summary>How many runs of scripts may follow from one another, the first included.</summary>
    public const int MaxDepth = 10;

    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, int> _waiting = new();
    private readonly Dictionary<(Guid Script, string Reason), (long At, long Since)> _told = [];
    private readonly Lock _gate = new();

    /// <summary>How many calls of a script are under way: waiting or running.</summary>
    /// <param name="script">The script.</param>
    /// <returns>The number.</returns>
    public int Waiting(Guid script) => _waiting.GetValueOrDefault(script);

    /// <summary>Starts a handler, unless a limit says no.</summary>
    /// <param name="listener">The handler.</param>
    /// <param name="payload">What it is given, as JSON.</param>
    /// <param name="at">When it was recorded.</param>
    /// <param name="depth">How many runs of scripts led here, this one included.</param>
    public void Start(Listener listener, string payload, DateTimeOffset at, int depth)
    {
        ArgumentNullException.ThrowIfNull(listener);
        var script = listener.Script;
        if (depth > MaxDepth)
        {
            Dropped(script, ScriptErrors.LimitChain);
        }
        else if (script.SkipStaleAfter is { } stale && time.GetUtcNow() - at > stale)
        {
            Dropped(script, ScriptErrors.EventStale);
        }
        else if (_waiting.AddOrUpdate(script.ScriptId, 1, (_, n) => n + 1) > script.Limits.MaxQueued + script.Limits.MaxConcurrent)
        {
            Ended(script.ScriptId);
            Dropped(script, ScriptErrors.LimitQueue);
        }
        else
        {
            _ = RunAsync(script, new ScriptInvocation(script.ScriptId, listener.Handler, payload, at) { Depth = depth });
        }
    }

    private async Task RunAsync(ScriptDocument script, ScriptInvocation invocation)
    {
        try
        {
            var result = await host.InvokeAsync(invocation, CancellationToken.None).ConfigureAwait(false);
            if (result.Error?.Code.Value is ScriptErrors.LimitQueue or ScriptErrors.EventStale or ScriptErrors.PayloadTooLarge && result.Outcome != ScriptInvocationOutcome.Failed)
            {
                Dropped(script, result.Error.Code.Value);
            }
        }
#pragma warning disable CA1031 // Nobody waits for it; the next one is tried as if nothing was.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ScriptingLog.TriggerFailed(logger, ex, script.Key, invocation.HandlerId);
        }
        finally
        {
            Ended(script.ScriptId);
        }
    }

    private void Ended(Guid script) => _waiting.AddOrUpdate(script, 0, (_, n) => n - 1);

    private void Dropped(ScriptDocument script, string reason)
    {
        metrics.Dropped(script.ScriptId.ToString("D"), reason);
        long count;
        lock (_gate)
        {
            var now = time.GetTimestamp();
            var key = (script.ScriptId, reason);
            var known = _told.TryGetValue(key, out var told);
            count = told.Since + 1;
            if (known && time.GetElapsedTime(told.At, now) < _minute)
            {
                _told[key] = (told.At, count);
                return;
            }

            _told[key] = (now, 0);
        }

        ScriptingLog.NotStarted(logger, script.Key, count, reason);
    }
}
