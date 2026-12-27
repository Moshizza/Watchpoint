using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Evaluation;

namespace Watchpoint.Rights.Internal.Escalation;

/// <summary><see cref="IRightsDelegation"/> by the rules of the <see cref="EscalationGuard"/>, for each grant the identity has.</summary>
internal sealed class RightsDelegation(IGrantStore grants, IRightsUserLookup users, EscalationGuard guard) : IRightsDelegation
{
    /// <inheritdoc />
    public DelegationRefusal? Check(UserId actor, UserId identity)
    {
        var giver = guard.For(actor);
        if (giver.Unable is { } unable)
        {
            return new DelegationRefusal(null, unable);
        }

        if (users.Find(identity) is not { } chosen)
        {
            return new DelegationRefusal(null, "identity_unknown");
        }

        if (giver.Administrator)
        {
            return null;
        }

        if (chosen.Administrator)
        {
            return new DelegationRefusal(null, "administrator");
        }

        foreach (var grant in grants.GetGrants(identity))
        {
            if (giver.Reason(grant) is { } reason)
            {
                return new DelegationRefusal(grant.Permission, reason);
            }
        }

        return null;
    }
}
