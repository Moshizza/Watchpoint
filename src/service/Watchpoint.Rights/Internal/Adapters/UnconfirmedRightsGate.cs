using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Storage;

namespace Watchpoint.Rights.Internal.Adapters;

/// <summary>A node that may have missed that a right was taken away lets signed-in users look, not act (spec RGT §11.1), as for sessions (IDN §6.2).</summary>
internal sealed class UnconfirmedRightsGate(RightsSync rights) : IApiWriteGate
{
    private static readonly Error _unconfirmed = RightsErrors.Unconfirmed();

    public Error? Refusal => rights.MayMissChanges ? _unconfirmed : null;

    public bool OperationReadsOnly => true;
}
