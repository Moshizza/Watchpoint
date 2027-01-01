namespace Watchpoint.Scripting.Contracts;

/// <summary>The error codes of scripting (SCR §13).</summary>
public static class ScriptErrors
{
    /// <summary>The handler threw (or the top-level code did).</summary>
    public const string ScriptError = "scr.script.error";

    /// <summary>An invocation of a replaced version did not finish within the drain time.</summary>
    public const string Terminated = "scr.script.terminated";

    /// <summary>The script is suspended after too many failures.</summary>
    public const string Suspended = "scr.script.suspended";

    /// <summary>An invocation used up its CPU time.</summary>
    public const string LimitCpu = "scr.limit.cpu";

    /// <summary>The isolate went over its heap.</summary>
    public const string LimitHeap = "scr.limit.heap";

    /// <summary>Too many active timers.</summary>
    public const string LimitTimers = "scr.limit.timers";

    /// <summary>Too many pending API calls.</summary>
    public const string LimitPending = "scr.limit.pending";

    /// <summary>The invocation queue of the script is full.</summary>
    public const string LimitQueue = "scr.limit.queue";

    /// <summary>A payload (argument, result, API call) over 1 MiB.</summary>
    public const string PayloadTooLarge = "scr.payload.too_large";

    /// <summary>An import of something other than the script's files, site libraries, bundled utilities and <c>watchpoint</c>.</summary>
    public const string ModuleNotAllowed = "scr.module.not_allowed";

    /// <summary>The script host is not running (or the script is not deployed).</summary>
    public const string HostUnavailable = "scr.host.unavailable";

    /// <summary>The site has no <c>opt.scripting</c> licence feature.</summary>
    public const string LicenceMissing = "scr.licence.missing";

    /// <summary>The API has no such method (or no gateway is installed).</summary>
    public const string ApiUnknownMethod = "scr.api.unknown_method";

    /// <summary>Invalid arguments of an API call or deployment.</summary>
    public const string ApiInvalidArguments = "scr.api.invalid_arguments";

    /// <summary>The identity of the script may not do this (permission or target).</summary>
    public const string ApiForbidden = "scr.api.forbidden";

    /// <summary>The identity does not exist, is no script user, or is switched off.</summary>
    public const string ApiIdentityUnusable = "scr.api.identity_unusable";

    /// <summary>A device, place, tag or calendar with this name or id does not exist, or the identity may not see it.</summary>
    public const string ApiNotFound = "scr.api.not_found";

    /// <summary>A name that fits more than one thing.</summary>
    public const string ApiAmbiguousName = "scr.api.ambiguous_name";

    /// <summary>More results than one call gives out.</summary>
    public const string ApiTooManyResults = "scr.api.too_many_results";

    /// <summary>Too many API calls in a short time.</summary>
    public const string LimitCalls = "scr.limit.calls";
}
