using Microsoft.ClearScript;

namespace Watchpoint.ScriptHost.Isolates;

/// <summary>
/// The only host object an isolate sees (SCR §5): passed once to the bootstrap function and captured in its closure, never put on
/// the global object. Only the members marked <see cref="ScriptMemberAttribute"/> are visible to script code; all of them work
/// with strings and numbers only. Every call runs on the isolate's thread. Public because ClearScript exposes members of public
/// types only; it cannot be created outside the host.
/// </summary>
[DefaultScriptUsage(ScriptAccess.None)]
public sealed class ApiBindings
{
    private readonly ScriptIsolate isolate;

    internal ApiBindings(ScriptIsolate isolate)
    {
        this.isolate = isolate;
    }

    /// <summary>Starts an API call; returns its id, or <c>!&lt;code&gt; &lt;message&gt;</c> when refused.</summary>
    [ScriptMember("Call", ScriptAccess.Full)]
    public string Call(string method, string args) => isolate.Call(method, args);

    /// <summary>An invocation's handler finished.</summary>
    [ScriptMember("Done", ScriptAccess.Full)]
    public void Done(string invocationId, bool ok, string result, string code, string message, string stack) =>
        isolate.Done(invocationId, ok, result, code, message, stack);

    /// <summary>A script log line.</summary>
    [ScriptMember("Log", ScriptAccess.Full)]
    public void Log(int level, string message) => isolate.Log(level, message);

    /// <summary>Creates a timer; returns its id, or <c>!scr.limit.timers …</c>.</summary>
    [ScriptMember("SetTimer", ScriptAccess.Full)]
    public string SetTimer(double milliseconds, bool repeat) => isolate.SetTimer(milliseconds, repeat);

    /// <summary>Removes a timer.</summary>
    [ScriptMember("ClearTimer", ScriptAccess.Full)]
    public void ClearTimer(int id) => isolate.ClearTimer(id);

    /// <summary>A timer callback failed.</summary>
    [ScriptMember("TimerFailed", ScriptAccess.Full)]
    public void TimerFailed(int id, string code, string message, string stack) => isolate.TimerFailed(id, code, message, stack);

    /// <summary><c>sha256</c> or <c>hmac-sha256</c> of UTF-8 text, as lowercase hex (@wp/crypto).</summary>
    [ScriptMember("Crypto", ScriptAccess.Full)]
#pragma warning disable CA1822 // Script members are instance members of the bindings object.
    public string Crypto(string operation, string data, string key) => ScriptIsolate.Crypto(operation, data, key);
#pragma warning restore CA1822
}
