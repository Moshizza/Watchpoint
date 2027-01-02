using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Hooks;

/// <summary>What is answered to a signed request, by whichever node took it.</summary>
/// <param name="Status">The status.</param>
/// <param name="Body">What the handler gave, as JSON; <see langword="null"/> for nothing.</param>
/// <param name="Code">Why there is no answer of the handler; <see langword="null"/> when there is one.</param>
/// <param name="Wrong">What is wrong with the body: path and code.</param>
internal sealed record HookAnswer(int Status, string? Body, string? Code = null, IReadOnlyDictionary<string, string>? Wrong = null)
{
    /// <summary>The largest answer of a handler, in bytes of its JSON.</summary>
    public const int MaxBody = 64 * 1024;

    /// <summary>An answer that the handler did not give.</summary>
    /// <param name="status">The status.</param>
    /// <param name="code">The code.</param>
    /// <returns>The answer.</returns>
    public static HookAnswer Refused(int status, string code) => new(status, null, code);

    /// <summary>The body does not fit.</summary>
    /// <param name="wrong">What is wrong.</param>
    /// <returns>The answer.</returns>
    public static HookAnswer Misfit(IEnumerable<FieldError> wrong) =>
        new(StatusCodes.Status400BadRequest, null, CommonErrorCodes.ValidationFailed.Value, wrong.DistinctBy(w => w.Path).ToDictionary(w => w.Path, w => w.Code.Value));

    /// <summary>What a handler returned.</summary>
    /// <param name="result">Its JSON.</param>
    /// <returns>The answer; <c>scr.hook.answer_invalid</c> when it is none.</returns>
    public static HookAnswer Of(string result)
    {
        using var json = JsonDocument.Parse(result);
        if (json.RootElement.ValueKind == JsonValueKind.Null)
        {
            return new HookAnswer(StatusCodes.Status204NoContent, null);
        }

        // A redirect would send the caller to wherever the script says; and it has no header to say where.
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("status", out var given) || given.ValueKind != JsonValueKind.Number
            || !given.TryGetInt32(out var status) || status is not (>= 200 and <= 299 or >= 400 and <= 599))
        {
            return Refused(StatusCodes.Status500InternalServerError, ScriptErrors.HookAnswerInvalid);
        }

        var body = json.RootElement.TryGetProperty("body", out var value) ? value.GetRawText() : null;
        return body is not null && System.Text.Encoding.UTF8.GetByteCount(body) > MaxBody ? Refused(StatusCodes.Status500InternalServerError, ScriptErrors.HookAnswerInvalid)
            : new HookAnswer(status, status is StatusCodes.Status204NoContent or StatusCodes.Status205ResetContent ? null : body);
    }
}
