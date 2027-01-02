using System.Text;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Triggers;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>
/// Messages between scripts (SCR §7 <c>messages</c>). All scripts of a site run on one node, so a message goes from one to the others in its memory and is kept nowhere:
/// whoever does not run misses it.
/// </summary>
/// <param name="table">Who listens.</param>
/// <param name="calls">Starts them; made when it is needed, because the script host it starts them in needs the API first.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The log.</param>
internal sealed class MessagesArea(TriggerTable table, Lazy<TriggerCalls> calls, TimeProvider time, ILogger<MessagesArea> logger) : IScriptApiArea
{
    /// <summary>The member of <c>on</c> that receives them.</summary>
    public const string Kind = "message";

    /// <summary>The messages a script may send in a minute.</summary>
    public const int PerMinute = 600;

    /// <summary>The messages at once after a quiet time: far fewer than may wait for a script, so that one sender alone does not take the place of what else starts it.</summary>
    public const int AtOnce = 100;

    /// <summary>The most bytes of a payload, as JSON.</summary>
    public const int MaxBytes = 64 * 1024;

    private readonly CallRates _rates = new(time, PerMinute / 60.0, AtOnce);

    public IReadOnlyList<ScriptApiMethod> Methods => [new("messages.publish", (call, _) => Task.FromResult(Publish(call)))];

    private Result<string> Publish(ScriptCall call)
    {
        var (channel, payload) = (call.Arguments[0].GetString()!, call.Arguments[1]);
        if (Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxBytes)
        {
            return Error.Create(ErrorKind.Unprocessable, ScriptErrors.LimitMessageSize, ("kilobytes", MaxBytes / 1024));
        }

        if (!_rates.Begin(call.Call.ScriptId, 1, int.MaxValue).TryGetValue(out var running, out _))
        {
            if (_rates.Tells(call.Call.ScriptId))
            {
                ScriptingLog.LimitBreached(logger, call.Call.ScriptKey, ScriptErrors.LimitMessages);
            }

            return Error.Create(ErrorKind.TooManyRequests, ScriptErrors.LimitMessages, ("max", PerMinute));
        }

        running.Dispose();
        var now = time.GetUtcNow();
        string? message = null;
        foreach (var listener in table.Current.Of(Kind, channel).Where(l => l.Script.ScriptId != call.Call.ScriptId))
        {
            message ??= ScriptJson.Write(new ScriptMessage(now, channel, call.Call.ScriptKey, payload));
            calls.Value.Start(listener, message, now, call.Cause.Depth + 1);
        }

        return "null";
    }
}
