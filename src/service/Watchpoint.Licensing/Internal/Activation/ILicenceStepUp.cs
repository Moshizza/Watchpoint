using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Licensing.Internal.Activation;

/// <summary>The step-up check of an import (spec LIC §11): IDN's, the same as for a critical command.</summary>
internal interface ILicenceStepUp
{
    Result Validate(string stepUpToken, SessionId session);
}

internal sealed class IdentityLicenceStepUp(IAuthenticationService authentication) : ILicenceStepUp
{
    public Result Validate(string stepUpToken, SessionId session) => authentication.ValidateStepUp(stepUpToken, session);
}
