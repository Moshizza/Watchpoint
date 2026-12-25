using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Enforcement;

/// <summary>
/// The seats of the desktop and web clients (spec LIC §10), asked at sign-in only: a session that exists is never closed
/// nor refused its refresh. Administrators have one seat more of each kind, the break-glass account is never refused.
/// The sessions are counted without a lock over the nodes, so two sign-ins at once on two nodes may let one too many in.
/// </summary>
internal sealed class SeatGuard(LicenceGuard guard, Func<ISessionRegistry> sessions) : ISessionAdmission
{
    /// <inheritdoc />
    public int Order => 200;

    /// <inheritdoc />
    public ValueTask<Result> AdmitAsync(User user, ClientContext client, AdmissionPhase phase, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(client);
        return ValueTask.FromResult(Admit(user, client, phase));
    }

    private Result Admit(User user, ClientContext client, AdmissionPhase phase)
    {
        if (phase != AdmissionPhase.SignIn || user.Kind == UserKind.BreakGlass || guard.SeatLimit(client.Kind) is not { } limit)
        {
            return Result.Success();
        }

        // A seat is a client instance, however many sessions it has; it is taken since its first one.
        var seats = sessions().ListActive(new SessionQuery(ClientKind: client.Kind))
            .GroupBy(s => s.ClientInstanceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Min(s => s.CreatedAt), StringComparer.Ordinal);
        var allowed = user.Administrator ? limit + 1 : limit;
        if (seats.ContainsKey(client.ClientInstanceId) || seats.Count < allowed)
        {
            return Result.Success();
        }

        // Full since the last seat within the limit was taken; no names.
        var taken = seats.Values.Order().ToList();
        var since = limit > 0 ? taken[Math.Min(limit, taken.Count) - 1] : (DateTimeOffset?)null;
        return Error.Create(ErrorKind.Forbidden, LicensingErrors.SeatsExhausted,
            ("kind", client.Kind.ToString().ToLowerInvariant()), ("since", since));
    }
}
