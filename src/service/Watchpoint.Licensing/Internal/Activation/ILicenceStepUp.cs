using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Licensing.Internal.Activation;

/// <summary>The step-up proof of an import (spec LIC §11): IDN's, used once, as for a critical command (CMD §5).</summary>
internal interface ILicenceStepUp
{
    Result Consume(string? token, SessionId session);
}

/// <summary>Valid for IDN and not used before; used proofs are remembered for longer than any proof lives.</summary>
internal sealed class OnceStepUp(Func<string, SessionId, Result> validate, TimeProvider time) : ILicenceStepUp
{
    private static readonly TimeSpan _remember = TimeSpan.FromDays(1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _used = new(StringComparer.Ordinal);

    public Result Consume(string? token, SessionId session)
    {
        if (string.IsNullOrEmpty(token))
        {
            return IdentityErrors.StepUpRequired();
        }

        var valid = validate(token, session);
        if (!valid.IsSuccess)
        {
            return valid;
        }

        var now = time.GetUtcNow();
        foreach (var (used, at) in _used)
        {
            if (at + _remember <= now)
            {
                _used.TryRemove(used, out _);
            }
        }

        return _used.TryAdd(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))), now)
            ? Result.Success()
            : IdentityErrors.StepUpInvalid();
    }
}
