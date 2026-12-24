using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Adapters;

/// <summary>Step-up proofs of IDN for a publish (spec CFG §7.1, IDN §5).</summary>
/// <param name="authentication">The sessions.</param>
internal sealed class IdentityPublishStepUp(IAuthenticationService authentication) : IPublishStepUp
{
    /// <inheritdoc />
    public Result Validate(PublishProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        return authentication.ValidateStepUp(proof.StepUpToken, proof.Session);
    }
}
