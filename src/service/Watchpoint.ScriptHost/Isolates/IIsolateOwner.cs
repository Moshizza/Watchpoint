using Watchpoint.Scripting.HostProtocol;

namespace Watchpoint.ScriptHost.Isolates;

/// <summary>Sends messages to the node; thread-safe, never blocks.</summary>
internal interface IHostOutbox
{
    void Send(HostMessage message);
}

/// <summary>What an isolate reports to the script runner that owns it. Called on the isolate's thread.</summary>
internal interface IIsolateOwner
{
    /// <summary>An API call is waiting for its result: route <see cref="ApiResult"/> with this id to <paramref name="isolate"/>.</summary>
    void CallStarted(string callId, ScriptIsolate isolate);

    /// <summary>The result of an API call arrived (or the isolate is gone).</summary>
    void CallEnded(string callId);

    /// <summary>An invocation ended (success, failure or limit); its slot is free.</summary>
    void InvocationEnded(ScriptIsolate isolate, InvocationResult result);

    /// <summary>The isolate died (heap limit or fatal engine error): it must be deployed again.</summary>
    void Faulted(ScriptIsolate isolate, ScriptError error);

    /// <summary>The isolate ran script code for <paramref name="used"/> (CPU share accounting).</summary>
    void SliceUsed(TimeSpan used);

    /// <summary>A draining isolate has no invocation left (or its drain time ran out); it can be disposed.</summary>
    void Drained(ScriptIsolate isolate);
}
