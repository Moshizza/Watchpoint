using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Enforcement;

/// <summary>Admission of one more remote host (spec LIC §10): none above the limit. Those that are paired are never asked.</summary>
internal sealed class RemoteHostGuard(LicenceGuard guard) : IRemoteHostAdmission
{
    public Result Admit(int inUse) => guard.RemoteHostLimit is { } limit && inUse >= limit
        ? Error.Create(ErrorKind.Unprocessable, LicensingErrors.QuotaExceeded, ("quota", "remoteHosts"), ("used", inUse), ("projected", inUse + 1), ("limit", limit))
        : Result.Success();
}
