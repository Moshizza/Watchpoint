using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>A call whose arguments fit the schema of its method.</summary>
/// <param name="Call">The call as the script host sent it.</param>
/// <param name="Identity">Who it acts as.</param>
/// <param name="Arguments">The arguments, a JSON array.</param>
internal sealed record ScriptCall(ScriptApiCall Call, ScriptIdentity Identity, JsonElement Arguments)
{
    /// <summary>Gets what the records of what it does say about where they come from.</summary>
    public ScriptCause Cause => new(ScriptId.From(Call.ScriptId), Call.Run?.Id, Call.Run?.Depth ?? Call.Depth);

    /// <summary>An argument; <see langword="null"/> when it was left out.</summary>
    /// <param name="index">Its position.</param>
    /// <returns>The argument.</returns>
    public JsonElement? Argument(int index) =>
        index < Arguments.GetArrayLength() && Arguments[index] is { ValueKind: not JsonValueKind.Null } value ? value : null;
}

/// <summary>A method of the script API.</summary>
/// <param name="Name">Its name, as in <c>schemas.json</c>.</param>
/// <param name="Run">What it does; the answer is JSON.</param>
/// <param name="Cost">What it takes from the calls a script has (SCR §5): more for one that reads much.</param>
internal sealed record ScriptApiMethod(string Name, Func<ScriptCall, CancellationToken, Task<Result<string>>> Run, int Cost = 1);

/// <summary>A part of the script API (SCR §7): it checks the rights of the identity for each target itself.</summary>
internal interface IScriptApiArea
{
    /// <summary>Gets its methods.</summary>
    IReadOnlyList<ScriptApiMethod> Methods { get; }
}
