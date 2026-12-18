namespace Watchpoint.Scripting.Contracts;

/// <summary>The outcome of an invocation (metric label <c>outcome</c>).</summary>
public enum ScriptInvocationOutcome
{
    /// <summary>The handler returned.</summary>
    Succeeded,

    /// <summary>The handler threw or broke a limit (counts towards suspension).</summary>
    Failed,

    /// <summary>Not run: the script is suspended, not deployed, its queue was full, the payload too large or the host unavailable.</summary>
    Refused,

    /// <summary>Not run: buffered while the host was down and older than <see cref="ScriptDocument.SkipStaleAfter"/>, or dropped from a full buffer.</summary>
    Skipped,
}
