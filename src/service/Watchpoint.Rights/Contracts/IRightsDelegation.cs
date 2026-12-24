using Watchpoint.Kernel.Ids;

namespace Watchpoint.Rights.Contracts;

/// <summary>
/// Whether somebody may let another identity act for them (spec RGT §10): a Script user chosen for an automation acts later, when nobody
/// checks who chose it. So whoever chooses it must hold every right it has.
/// </summary>
public interface IRightsDelegation
{
    /// <summary>The first right of <paramref name="identity"/> that <paramref name="actor"/> could not give it.</summary>
    /// <param name="actor">Who chooses the identity.</param>
    /// <param name="identity">The identity.</param>
    /// <returns>The right, or <see langword="null"/> when the actor may choose the identity.</returns>
    DelegationRefusal? Check(UserId actor, UserId identity);
}

/// <summary>A right an actor could not give.</summary>
/// <param name="Permission">The permission; <see langword="null"/> when the identity is an administrator, or a user does not exist.</param>
/// <param name="Reason">Why: the reasons of <c>rights.escalation.denied</c>, <c>administrator</c> or <c>identity_unknown</c>.</param>
public sealed record DelegationRefusal(PermissionCode? Permission, string Reason);
