namespace Watchpoint.ScriptHost.Isolates;

/// <summary>The error codes the script host reports (SCR §13).</summary>
internal static class ScriptErrorCodes
{
    public const string Cpu = "scr.limit.cpu";
    public const string Heap = "scr.limit.heap";
    public const string Timers = "scr.limit.timers";
    public const string Pending = "scr.limit.pending";
    public const string Queue = "scr.limit.queue";
    public const string PayloadTooLarge = "scr.payload.too_large";
    public const string ScriptError = "scr.script.error";
    public const string Terminated = "scr.script.terminated";
    public const string NotDeployed = "scr.host.unavailable";
    public const string InvalidArguments = "scr.api.invalid_arguments";
    public const string CompileFailed = "scr.compile.failed";
}

/// <summary>An import the module loader refused (<c>scr.module.not_allowed</c>).</summary>
/// <param name="code">The error code.</param>
/// <param name="message">The message.</param>
internal sealed class ScriptModuleException(string code, string message) : IOException(message)
{
    public string Code { get; } = code;
}
