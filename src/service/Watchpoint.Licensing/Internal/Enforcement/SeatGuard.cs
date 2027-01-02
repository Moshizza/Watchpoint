using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.UsageCalculation;

namespace Watchpoint.Licensing.Internal.Enforcement;

/// <summary>
/// The seats of the desktop and web clients and the mobile users (spec LIC §10), asked at sign-in only: a session that exists is never closed
/// nor refused its refresh. Administrators have one seat more of each kind, the break-glass account is never refused.
/// The mobile users are named: who was one in the last 30 days stays one, a new one above the limit is refused.
/// Both are counted without a lock over the nodes, so two sign-ins at once on two nodes may let one too many in.
/// </summary>
internal sealed class SeatGuard(LicenceGuard guard, Func<ISessionRegistry> sessions, Func<UsageCalculator> usage, ILogger<SeatGuard>? logger = null) : ISessionAdmission
{
    /// <inheritdoc />
    public int Order => 200;

    /// <inheritdoc />
    public async ValueTask<Result> AdmitAsync(User user, ClientContext client, AdmissionPhase phase, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(client);
        if (phase != AdmissionPhase.SignIn || user.Kind == UserKind.BreakGlass)
        {
            return Result.Success();
        }

        return client.Kind == ClientKind.Mobile ? await AdmitMobileAsync(user, ct).ConfigureAwait(false) : AdmitSeat(user, client);
    }

    private async Task<Result> AdmitMobileAsync(User user, CancellationToken ct)
    {
        if (guard.MobileUserLimit is not { } limit)
        {
            return Result.Success();
        }

        IReadOnlySet<UserId> users;
        try
        {
            users = await usage().MobileUsersAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nobody is kept out because the licence cannot be looked at.
            LicensingLog.MobileUsersNotCounted(logger ?? NullLogger<SeatGuard>.Instance, ex);
            return Result.Success();
        }

        return users.Count < limit || users.Contains(user.Id) ? Result.Success() : Error.Create(ErrorKind.Forbidden, LicensingErrors.MobileUsersExhausted);
    }

    private Result AdmitSeat(User user, ClientContext client)
    {
        if (guard.SeatLimit(client.Kind) is not { } limit)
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
