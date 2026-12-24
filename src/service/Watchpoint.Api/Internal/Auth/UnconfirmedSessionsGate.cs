using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Auth;

/// <summary>
/// A node that may have missed revocations (spec IDN §6.2) lets signed-in users look, not act: a session revoked elsewhere can
/// then do no harm here, and the operators keep their screens while the database is down.
/// </summary>
internal sealed class UnconfirmedSessionsGate(ISessionRegistry sessions) : IApiWriteGate
{
    private static readonly Error _unconfirmed = IdentityErrors.SessionsUnconfirmed();

    public Error? Refusal => sessions.MayMissRevocations ? _unconfirmed : null;

    public bool OperationReadsOnly => true;
}
