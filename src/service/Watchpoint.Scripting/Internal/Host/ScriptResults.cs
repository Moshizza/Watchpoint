using System.Globalization;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.HostProtocol;

namespace Watchpoint.Scripting.Internal.Host;

/// <summary>Maps host results to <see cref="ScriptInvocationResult"/> and builds the node's own refusals.</summary>
internal static class ScriptResults
{
    /// <summary>The codes that are the script's fault and count towards suspension (SCR §5).</summary>
    private static readonly HashSet<string> _counted = new(StringComparer.Ordinal)
    {
        ScriptErrors.ScriptError, ScriptErrors.LimitCpu, ScriptErrors.LimitHeap, ScriptErrors.LimitTimers, ScriptErrors.LimitPending, ScriptErrors.LimitCalls,
        ScriptErrors.PayloadTooLarge, ScriptErrors.ModuleNotAllowed, ScriptErrors.ApiInvalidArguments,
    };

    /// <summary>The codes of invocations that did not run.</summary>
    private static readonly HashSet<string> _refused = new(StringComparer.Ordinal)
    {
        ScriptErrors.HostUnavailable, ScriptErrors.LimitQueue, ScriptErrors.Suspended,
    };

    /// <summary>Whether an error is the script's fault (counted by the failure policy).</summary>
    public static bool Counts(string code) => _counted.Contains(code);

    /// <summary>Whether an error is a limit breach (event 3021).</summary>
    public static bool IsLimit(string code) => code.StartsWith("scr.limit.", StringComparison.Ordinal);

    public static ScriptInvocationResult From(InvocationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var cpu = TimeSpan.FromMilliseconds(result.CpuMs);
        var duration = TimeSpan.FromMilliseconds(result.DurationMs);
        if (result.Ok)
        {
            return new(ScriptInvocationOutcome.Succeeded, result.Result, null, result.Version, cpu, duration);
        }

        var error = result.Error ?? new ScriptError { Code = ScriptErrors.ScriptError };
        var outcome = _refused.Contains(error.Code) ? ScriptInvocationOutcome.Refused : ScriptInvocationOutcome.Failed;
        return new(outcome, string.Empty, ToError(error), result.Version, cpu, duration);
    }

    public static Error ToError(ScriptError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var kind = error.Code switch
        {
            ScriptErrors.HostUnavailable => ErrorKind.Unavailable,
            ScriptErrors.LimitQueue => ErrorKind.TooManyRequests,
            ScriptErrors.Suspended => ErrorKind.Conflict,
            ScriptErrors.LicenceMissing => ErrorKind.Forbidden,
            _ => ErrorKind.Unprocessable,
        };
        return Error.Create(kind, string.IsNullOrEmpty(error.Code) ? ScriptErrors.ScriptError : error.Code, ("message", error.Message)) with
        {
            DeveloperDetail = string.IsNullOrEmpty(error.Stack) ? error.Message : error.Message + "\n" + error.Stack,
        };
    }

    public static ScriptInvocationResult Refused(string code, string message) =>
        new(ScriptInvocationOutcome.Refused, string.Empty, ToError(new ScriptError { Code = code, Message = message }), 0, TimeSpan.Zero, TimeSpan.Zero);

    public static ScriptInvocationResult Skipped(string message) =>
        new(ScriptInvocationOutcome.Skipped, string.Empty, ToError(new ScriptError { Code = ScriptErrors.HostUnavailable, Message = message }), 0, TimeSpan.Zero, TimeSpan.Zero);

    /// <summary>What an error says besides its text, for <c>WatchpointError.details</c>: its arguments, and what does not fit in <c>fields</c>; empty when there is nothing.</summary>
    public static string DetailsOf(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (error.Args.Count == 0 && error.FieldErrors.Count == 0)
        {
            return string.Empty;
        }

        var details = new JsonObject();
        foreach (var (name, value) in error.Args)
        {
            details[name] = ValueOf(value);
        }

        if (error.FieldErrors.Count > 0)
        {
            details["fields"] = new JsonArray([.. error.FieldErrors.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["code"] = f.Code.Value })]);
        }

        return details.ToJsonString();
    }

    private static JsonValue? ValueOf(object? value) => value switch
    {
        null => null,
        bool flag => JsonValue.Create(flag),
        int number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        decimal number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };
}
