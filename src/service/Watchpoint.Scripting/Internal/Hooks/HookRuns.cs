using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Triggers;

namespace Watchpoint.Scripting.Internal.Hooks;

/// <summary>Runs the handlers of webhooks on the node that runs the scripts (SCR §8), each signed request once.</summary>
internal sealed class HookRuns(TriggerTable table, IScriptHost host, IHookCalls calls, HookSecrets secrets, INodeCalls nodes, TimeProvider time, ILogger<HookRuns> logger)
{
    /// <summary>The trigger.</summary>
    public const string Kind = "webhook";

    /// <summary>The topic under which the other nodes ask this one.</summary>
    public const string Topic = "scripthook";

    /// <summary>How many signed requests a webhook takes in a minute.</summary>
    public const int PerMinute = 60;

    /// <summary>The key they ask with: one node runs all scripts.</summary>
    public static readonly Guid Key = new("5c1b7a0e-6f0d-4f6e-9b57-0c7d3a0f8e21");

    /// <summary>How long a handler has until the sender is answered without it.</summary>
    public static readonly TimeSpan RunsFor = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan _look = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _retry = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid, string), CallRates> _rates = [];

    /// <summary>Whether a script of this node has a webhook of this name.</summary>
    /// <param name="script">The script.</param>
    /// <param name="hook">The name.</param>
    /// <returns>Whether it has.</returns>
    public bool Has(Guid script, string hook) => Find(script, hook) is not null;

    /// <summary>Answers the other nodes, and deletes what is over, until this node runs the scripts no more.</summary>
    /// <param name="ct">The lease went, or the node stops.</param>
    /// <returns>A task.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        IAsyncDisposable? listening = null;
        try
        {
            while (true)
            {
                var (changed, wait) = (table.Changed, _look);
                try
                {
                    listening ??= await nodes.ListenAsync(Topic, Key, async question =>
                        JsonSerializer.SerializeToUtf8Bytes(await AnswerAsync(JsonSerializer.Deserialize<HookQuestion>(question.Span)!).ConfigureAwait(false)), ct).ConfigureAwait(false);
                    await calls.TidyAsync(time.GetUtcNow(), ct).ConfigureAwait(false);

                    // A version that loaded says which webhooks there are. One that did not, or does not run, says nothing.
                    foreach (var (script, hooks) in table.Hooks)
                    {
                        await secrets.KeepOnlyAsync(script, hooks, ct).ConfigureAwait(false);
                    }
                }
#pragma warning disable CA1031 // The database or the log is away for a moment: it is tried again.
                catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    ScriptingLog.HooksNotLookedAfter(logger, ex);
                    (changed, wait) = (Task.Delay(Timeout.Infinite, ct), _retry);
                }

                await Task.WhenAny(changed, Task.Delay(wait, time, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            if (listening is not null)
            {
                await listening.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Answers a request. It trusts no other node to have looked at the signature.</summary>
    /// <param name="question">The request.</param>
    /// <returns>The answer.</returns>
    public async Task<HookAnswer> AnswerAsync(HookQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (Find(question.Script, question.Hook) is not { } listener)
        {
            return HookAnswer.Refused(StatusCodes.Status503ServiceUnavailable, ScriptErrors.HostUnavailable);
        }

        if (question.Header is null)
        {
            return new HookAnswer(StatusCodes.Status204NoContent, null);
        }

        var now = time.GetUtcNow();
        if (HookSignature.Parse(question.Header) is not { } signature || !signature.IsFresh(now)
            || await secrets.MatchesAsync(question.Script, question.Hook, signature, question.Body, CancellationToken.None).ConfigureAwait(false) != true)
        {
            return HookAnswer.Refused(StatusCodes.Status401Unauthorized, CommonErrorCodes.Unauthenticated.Value);
        }

        // Only what is signed counts: nobody else can use up the requests of the one who may.
        if (!Counts(listener))
        {
            return HookAnswer.Refused(StatusCodes.Status429TooManyRequests, CommonErrorCodes.RateLimited.Value);
        }

        if (Read(question.Body) is not { } body)
        {
            return HookAnswer.Misfit([CommonErrors.InvalidFormatAt(string.Empty, "JSON object")]);
        }

        if (listener.Schema?.Check(body) is { Count: > 0 } wrong)
        {
            return HookAnswer.Misfit(wrong);
        }

        if (host.GetState(question.Script) is not { Suspended: false })
        {
            return HookAnswer.Refused(StatusCodes.Status503ServiceUnavailable, ScriptErrors.HostUnavailable);
        }

        // The same signed request can be sent for as long as its signature is fresh, so it is known for as long.
        var call = new HookCall(question.Script, question.Hook, signature.Id is { } own ? "id:" + own : "v1:" + Convert.ToHexStringLower(signature.Mac.Span));
        var until = (signature.At > now ? signature.At : now) + HookSignature.Tolerance;
        (bool IsNew, HookAnswer? Kept) taken;
        try
        {
            taken = await calls.TakeAsync(call, now, until, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Without the note the same request could start the handler twice: it does not start.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ScriptingLog.HookNotNoted(logger, ex, listener.Script.Key, question.Hook);
            return HookAnswer.Refused(StatusCodes.Status503ServiceUnavailable, CommonErrorCodes.Unavailable.Value);
        }

        if (!taken.IsNew)
        {
            return taken.Kept ?? HookAnswer.Refused(StatusCodes.Status409Conflict, ScriptErrors.HookRunning);
        }

        var id = signature.Id ?? Convert.ToHexStringLower(SHA256.HashData(signature.Mac.Span))[..32];
        var (answer, ran) = await StartAsync(listener, ScriptJson.Write(new ScriptWebhookRequest(id, now, body)), now).ConfigureAwait(false);
        try
        {
            await (ran ? calls.KeepAsync(call, answer, CancellationToken.None) : calls.ReleaseAsync(call, CancellationToken.None)).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The sender has the answer; the same request is refused for as long as it is known.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ScriptingLog.HookNotNoted(logger, ex, listener.Script.Key, question.Hook);
        }

        return answer;
    }

    private async Task<(HookAnswer Answer, bool Ran)> StartAsync(Listener listener, string payload, DateTimeOffset now)
    {
        // Not cancelled when the time is over: what a handler has begun it ends, within the limits of every run.
        var run = host.InvokeAsync(new ScriptInvocation(listener.Script.ScriptId, listener.Handler, payload, now), CancellationToken.None);
        try
        {
            var result = await run.WaitAsync(RunsFor, time).ConfigureAwait(false);
            return result.Outcome switch
            {
                ScriptInvocationOutcome.Succeeded => (HookAnswer.Of(result.Result), true),
                ScriptInvocationOutcome.Failed => (HookAnswer.Refused(StatusCodes.Status500InternalServerError, result.Error?.Code.Value ?? ScriptErrors.ScriptError), true),

                // The script host can have ended in the middle of it: nobody knows how far the handler got, so it counts as run.
                _ => (HookAnswer.Refused(StatusCodes.Status503ServiceUnavailable, result.Error?.Code.Value ?? ScriptErrors.HostUnavailable), result.Error is null or { Code.Value: ScriptErrors.HostUnavailable }),
            };
        }
        catch (TimeoutException)
        {
            return (HookAnswer.Refused(StatusCodes.Status504GatewayTimeout, ScriptErrors.HookTimeout), true);
        }
    }

    private Listener? Find(Guid script, string hook) => table.Current.Of(Kind, hook).FirstOrDefault(l => l.Script.ScriptId == script);

    private static string NameOf(Listener listener) => listener.Filter.GetString()!;

    private bool Counts(Listener listener)
    {
        CallRates? rates;
        lock (_gate)
        {
            var key = (listener.Script.ScriptId, NameOf(listener));
            if (!_rates.TryGetValue(key, out rates))
            {
                // Those of scripts and webhooks that are gone.
                foreach (var gone in _rates.Keys.Where(k => !Has(k.Item1, k.Item2)).ToList())
                {
                    _rates.Remove(gone);
                }

                _rates[key] = rates = new CallRates(time, PerMinute / 60.0, PerMinute);
            }
        }

        if (!rates.Begin(listener.Script.ScriptId, 1, int.MaxValue).TryGetValue(out var counted, out _))
        {
            if (rates.Tells(listener.Script.ScriptId))
            {
                ScriptingLog.LimitBreached(logger, listener.Script.Key, CommonErrorCodes.RateLimited.Value);
            }

            return false;
        }

        counted.Dispose();
        return true;
    }

    private static JsonElement? Read(byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object ? json.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
