using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Contracts;

/// <summary>
/// Takes step-up proofs that count once (spec IDN §10): the proof belongs to the session, is not expired and was not used here before. One instance per kind
/// of action.
/// </summary>
/// <param name="authentication">The check of the proof.</param>
/// <param name="time">The clock.</param>
public sealed class SingleUseStepUp(IAuthenticationService authentication, TimeProvider time)
{
    /// <summary>Longer than any proof lives.</summary>
    private static readonly TimeSpan _remember = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _used = new(StringComparer.Ordinal);

    /// <summary>Uses a proof up.</summary>
    /// <param name="proof">The proof of the request.</param>
    /// <param name="session">The session of the request.</param>
    /// <returns>Success, <c>identity.stepup.required</c> or <c>identity.stepup.invalid</c>.</returns>
    public Result Consume(string? proof, SessionId session)
    {
        if (string.IsNullOrEmpty(proof))
        {
            return IdentityErrors.StepUpRequired();
        }

        var valid = authentication.ValidateStepUp(proof, session);
        if (!valid.IsSuccess)
        {
            return valid;
        }

        var now = time.GetUtcNow();
        if (!_used.TryAdd(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(proof))), now))
        {
            return IdentityErrors.StepUpInvalid();
        }

        foreach (var (used, _) in _used.Where(u => u.Value + _remember <= now))
        {
            _used.TryRemove(used, out _);
        }

        return Result.Success();
    }
}
