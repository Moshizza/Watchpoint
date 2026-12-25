using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Events.Internal.Privacy;

/// <summary>The step-up proof that an erase needs (spec HIS §12): it belongs to the session, is not expired and is used once, as for critical commands (CMD §5).</summary>
/// <param name="validate">The check of IDN.</param>
/// <param name="time">The clock.</param>
internal sealed class ErasureProof(Func<string, SessionId, Result> validate, TimeProvider time)
{
    /// <summary>Longer than any proof lives.</summary>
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
        if (!_used.TryAdd(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))), now))
        {
            return IdentityErrors.StepUpInvalid();
        }

        foreach (var (used, at) in _used)
        {
            if (at + _remember <= now)
            {
                _used.TryRemove(used, out _);
            }
        }

        return Result.Success();
    }
}
