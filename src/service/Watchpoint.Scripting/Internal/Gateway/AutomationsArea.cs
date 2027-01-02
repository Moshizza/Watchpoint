using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>Starts automations for scripts (SCR §7 <c>automations</c>): only those made to be called, and only with the right of the identity for their whole place.</summary>
internal sealed class AutomationsArea(IAutomationStarts automations, ScriptErrorTexts texts, TimeProvider time, ILogger<AutomationsArea> logger) : IScriptApiArea
{
    /// <summary>The starts a script may ask for in a minute: a tenth of what all automations of the site have.</summary>
    public const int PerMinute = 60;

    /// <summary>How long a script waits for the end of a run when it does not say.</summary>
    public const int WaitsSeconds = 60;

    /// <summary>How long it may take until it is decided whether a run begins.</summary>
    public static readonly TimeSpan DecidedWithin = TimeSpan.FromSeconds(30);

    private readonly CallRates _rates = new(time, PerMinute / 60.0, PerMinute);

    public IReadOnlyList<ScriptApiMethod> Methods => [new("automations.start", StartAsync, Cost: 10), new("automations.run", RunAsync, Cost: 10)];

    private async Task<Result<string>> StartAsync(ScriptCall call, CancellationToken ct)
    {
        if (!(await AskAsync(call, ct).ConfigureAwait(false)).TryGetValue(out var run, out var refused))
        {
            return refused;
        }

        using var over = new CancellationTokenSource(DecidedWithin, time);
        return await WaitAsync(run, end: false, over.Token, ct).ConfigureAwait(false) switch
        {
            { Started: false } no => NotStarted(no),
            { } => ScriptJson.Write(new ScriptAutomationRun(run.Value)),

            // It may still begin.
            _ => Error.Unavailable(ScriptErrors.ApiNotConfirmed),
        };
    }

    private async Task<Result<string>> RunAsync(ScriptCall call, CancellationToken ct)
    {
        var seconds = call.Argument(2) is { } options && options.TryGetProperty("timeoutSeconds", out var asked) ? asked.GetInt32() : WaitsSeconds;
        using var over = new CancellationTokenSource(TimeSpan.FromSeconds(seconds), time);
        if (!(await AskAsync(call, ct).ConfigureAwait(false)).TryGetValue(out var run, out var refused))
        {
            return refused;
        }

        return await WaitAsync(run, end: true, over.Token, ct).ConfigureAwait(false) switch
        {
            { Started: false } no => NotStarted(no),
            { Error: { } code } => ScriptJson.Write(new ScriptAutomationResult(run.Value, false, new ScriptCommandError(code, texts.Of(code, new Dictionary<string, object?>(), call.Identity.Language)))),
            { } => ScriptJson.Write(new ScriptAutomationResult(run.Value, true, null)),
            null when over.IsCancellationRequested => Error.Create(ErrorKind.Unavailable, ScriptErrors.ApiTimeout, ("seconds", seconds)),
            _ => Error.Unavailable(ScriptErrors.ApiNotConfirmed),
        };
    }

    /// <summary>Asks for the run; the same one each time, so a log that answers late does not make two.</summary>
    private async Task<Result<AutomationRunId>> AskAsync(ScriptCall call, CancellationToken ct)
    {
        var name = call.Arguments[0].GetString()!;
        if (automations.Find(call.Identity.UserId, name) is not { } automation)
        {
            return SiteNames.NotFound(name);
        }

        if (!_rates.Begin(call.Call.ScriptId, 1, int.MaxValue).TryGetValue(out var counted, out _))
        {
            if (_rates.Tells(call.Call.ScriptId))
            {
                ScriptingLog.LimitBreached(logger, call.Call.ScriptKey, ScriptErrors.LimitAutomations);
            }

            return Error.Create(ErrorKind.TooManyRequests, ScriptErrors.LimitAutomations, ("max", PerMinute));
        }

        using (counted)
        {
            var start = new AutomationStart(automation, call.Argument(1), call.Identity.UserId, $"script|{Guid.NewGuid():N}", time.UtcNowMs(), "script." + call.Call.ScriptKey, null, null)
            {
                Script = call.Cause,
            };
            return await LogAnswers.AskAsync(c => automations.StartAsync(start, c), e => Named(e, name), time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>What became of the run; <see langword="null"/> when that is not known, or not in time.</summary>
    private async Task<AutomationOutcome?> WaitAsync(AutomationRunId run, bool end, CancellationToken over, CancellationToken ct)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(over, ct);
        try
        {
            return await automations.WaitAsync(run, end, both.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The rules for starts refused it: the script hears which one.</summary>
    private static Error NotStarted(AutomationOutcome outcome) => Error.Create(ErrorKind.Conflict, outcome.Error ?? AutomationErrors.StartCannotRun);

    private static Error Named(Error error, string name) => error.Code.Value switch
    {
        AutomationErrors.IdentityMissingRights => Error.Create(error.Kind, ScriptErrors.ApiForbidden, [.. error.Args.Select(a => (a.Key, a.Value))]),
        AutomationErrors.AutomationNotFound => SiteNames.NotFound(name),
        _ when error.FieldErrors.Count > 0 => Error.Validation(ScriptErrors.ApiInvalidArguments, [.. error.FieldErrors.Select(f => f with { Path = "/1" + f.Path["/parameters".Length..] })]),
        _ => error,
    };
}
