using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>
/// Answers the API calls of scripts (SCR §7). The script host is not trusted to have checked anything: every call is counted, its
/// identity looked up, its arguments held against the schema, and the rights checked by the method for each target.
/// </summary>
internal sealed class ScriptApiGateway(
    IEnumerable<IScriptApiArea> areas, ScriptSchemas schemas, CallRates rates, ScriptErrorTexts texts, IUserDirectory users, IPermissionEvaluator evaluator,
    TimeProvider time, ILogger logger) : IScriptApiDispatcher
{
    private readonly FrozenDictionary<string, ScriptApiMethod> _methods = areas.SelectMany(a => a.Methods).ToFrozenDictionary(m => m.Name, StringComparer.Ordinal);

    /// <summary>Gets the methods it answers.</summary>
    public IEnumerable<string> Methods => _methods.Keys;

    public async Task<Result<string>> DispatchAsync(ScriptApiCall apiCall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(apiCall);
        var identity = new ScriptIdentity(apiCall.Identity, users, evaluator, time);
        var answer = await AnswerAsync(apiCall, identity, ct).ConfigureAwait(false);

        // What a module says for developers stays in the node.
        return answer.IsSuccess ? answer : answer.Error with { DeveloperDetail = texts.Of(answer.Error, identity.Language) };
    }

    private async Task<Result<string>> AnswerAsync(ScriptApiCall call, ScriptIdentity identity, CancellationToken ct)
    {
        _methods.TryGetValue(call.Method, out var method);
        if (!rates.Begin(call.ScriptId, method?.Cost ?? 1, call.MaxPending).TryGetValue(out var pending, out var limit))
        {
            return limit;
        }

        using (pending)
        {
            if (method is null)
            {
                return Error.Create(ErrorKind.NotFound, ScriptErrors.ApiUnknownMethod);
            }

            if (!identity.IsAuthenticated)
            {
                return Error.Forbidden(ScriptErrors.ApiIdentityUnusable);
            }

            try
            {
                using var arguments = JsonDocument.Parse(call.Arguments);
                var problems = schemas.Method(method.Name, arguments.RootElement);
                return problems.Count > 0
                    ? Error.Validation(ScriptErrors.ApiInvalidArguments, problems)
                    : await method.Run(new ScriptCall(call, identity, arguments.RootElement), ct).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Error.Create(ErrorKind.Validation, ScriptErrors.ApiInvalidArguments);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Error.Unavailable(ScriptErrors.HostUnavailable);
            }
#pragma warning disable CA1031 // Without an answer the script would wait for ever; what went wrong is in the log only.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ScriptingLog.CallFailed(logger, ex, call.ScriptKey, call.Method);
                return CommonErrors.Internal("The call failed in the node.");
            }
        }
    }
}
