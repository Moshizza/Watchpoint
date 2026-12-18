using Watchpoint.Kernel.Results;

namespace Watchpoint.Scripting.Contracts;

/// <summary>
/// Executes the API calls of scripts (the gateway, SCR §7, T8.04) under the script's identity and rights. Without one, every call
/// fails with <c>scr.api.unknown_method</c>.
/// </summary>
public interface IScriptApiDispatcher
{
    /// <summary>Executes one call.</summary>
    /// <param name="apiCall">The call.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The result as JSON, or the error thrown in the script.</returns>
    Task<Result<string>> DispatchAsync(ScriptApiCall apiCall, CancellationToken ct);
}
