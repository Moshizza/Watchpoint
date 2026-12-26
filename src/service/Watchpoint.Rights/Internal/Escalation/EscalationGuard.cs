using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Evaluation;

namespace Watchpoint.Rights.Internal.Escalation;

/// <summary>
/// Protection against privilege escalation (spec RGT §10): nobody edits their own grants; administrators may grant anything;
/// others need <c>config.rights.edit</c> and may only give a grant they hold themselves with a containing scope, the same
/// schedule or always, and constraints that are not weaker than their own. Removing grants needs only <c>config.rights.edit</c>.
/// </summary>
internal sealed class EscalationGuard(IGrantStore grants, IRightsUserLookup users, IPermissionCatalogue catalogue, RightsEvaluator evaluator,
    TimeProvider time, ILogger<EscalationGuard> logger)
{
    /// <summary>The permission needed to edit the rights of others.</summary>
    public static readonly PermissionCode EditRights = PermissionCode.FromTrusted("config.rights.edit");

    /// <summary>Whether <paramref name="actor"/> may change the grants of <paramref name="target"/> at all.</summary>
    /// <param name="actor">The acting user.</param>
    /// <param name="target">The user whose grants change.</param>
    /// <returns>Success, <c>rights.self_change_forbidden</c> or <c>rights.escalation.denied</c> (reason <c>rights_edit_required</c>).</returns>
    public Result CanEdit(UserId actor, UserId target)
    {
        return actor == target ? RightsErrors.SelfChangeForbidden() : RequireEditRights(actor);
    }

    /// <summary>Whether <paramref name="actor"/> may edit the rights of others (administrator or <c>config.rights.edit</c>).</summary>
    /// <param name="actor">The acting user.</param>
    /// <returns>Success, or <c>rights.escalation.denied</c> (reason <c>rights_edit_required</c> or <c>actor_unknown</c>).</returns>
    public Result RequireEditRights(UserId actor)
    {
        var a = users.Find(actor);
        if (a is null)
        {
            return Deny(actor, EditRights.Value, "actor_unknown");
        }

        return a.Administrator || evaluator.HasPermission(actor, EditRights, time.GetUtcNow()) ? Result.Success() : Deny(actor, EditRights.Value, "rights_edit_required");
    }

    /// <summary>Whether <paramref name="actor"/> could create <paramref name="grant"/> (the target is not checked: see <see cref="CanEdit"/>).</summary>
    /// <param name="actor">The acting user.</param>
    /// <param name="grant">The grant to give.</param>
    /// <returns>Success, or <c>rights.escalation.denied</c> with the reason.</returns>
    public Result CanGrant(UserId actor, RightGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return Reason(actor, grant) is { } reason ? Deny(actor, grant.Permission.Value, reason) : Result.Success();
    }

    /// <summary>Whether <paramref name="actor"/> could create <paramref name="grant"/>, without logging; <see langword="null"/> when allowed.</summary>
    /// <param name="actor">The acting user.</param>
    /// <param name="grant">The grant to give.</param>
    /// <returns>The reason it is denied, or <see langword="null"/>.</returns>
    public string? Reason(UserId actor, RightGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var a = users.Find(actor);
        if (a is null)
        {
            return "actor_unknown";
        }

        if (a.Administrator)
        {
            return null;
        }

        var held = grants.GetGrants(actor).Where(g => catalogue.Matches(g.Permission, grant.Permission)).ToList();
        if (held.Count == 0)
        {
            return "permission_not_held";
        }

        held = [.. held.Where(g => g.ScheduleCalendar is null || string.Equals(g.ScheduleCalendar, grant.ScheduleCalendar, StringComparison.Ordinal))];
        if (held.Count == 0)
        {
            return "schedule_not_held";
        }

        if (!Cover(held, grant.Scope))
        {
            return "scope_wider";
        }

        // A limit counts for the places it is held for: what allows each limit of the new grant must cover the whole of its scope.
        return Limits(grant.Constraints).All(allows => Cover(held.Where(g => allows(g.Constraints)), grant.Scope)) ? null : "constraints_weaker";
    }

    private bool Cover(IEnumerable<RightGrant> held, GrantScope scope) =>
        ScopeContainment.Contains([.. held.Select(g => g.Scope)], scope, evaluator.ScopeCoversDevice, evaluator.LocationWithin);

    /// <summary>
    /// What a held grant must be like to allow a new one, limit by limit. The same as joining the grants that match a target (spec RGT §6 step 5,
    /// <see cref="RightsEvaluator.Combine"/>) and comparing, for every target: each limit is joined for itself, so one grant may allow one and another the next.
    /// </summary>
    private static IEnumerable<Func<GrantConstraints, bool>> Limits(GrantConstraints given)
    {
        yield return own => !own.RequireReason || given.RequireReason;
        yield return own => !own.RequireFourEyes || given.RequireFourEyes;
        yield return own => !own.RequireStepUp || given.RequireStepUp;
        yield return own => own.MaxDuration is not { } longest || given.MaxDuration <= longest;
        yield return own => own.MaxLookback is not { } furthest || given.MaxLookback <= furthest;

        // Ranges and clients are joined, so their ends and members can come from different grants.
        yield return own => own.Priorities is not { } p || given.Priorities?.Min >= p.Min;
        yield return own => own.Priorities is not { } p || given.Priorities?.Max <= p.Max;
        yield return own => given.EffectivePtzPriority <= own.EffectivePtzPriority;
        if (given.ClientKinds is null)
        {
            yield return own => own.ClientKinds is null;
            yield break;
        }

        foreach (var kind in given.ClientKinds)
        {
            yield return own => own.ClientKinds is null || own.ClientKinds.Contains(kind);
        }
    }

    /// <summary>
    /// Checks a change of a target's grants: the actor may edit the target, and every grant of <paramref name="after"/> that
    /// is not in <paramref name="before"/> (by identity) must pass <see cref="CanGrant"/>. Removals need nothing more.
    /// </summary>
    /// <param name="actor">The acting user.</param>
    /// <param name="target">The user whose grants change.</param>
    /// <param name="before">The grants now.</param>
    /// <param name="after">The new grants.</param>
    /// <returns>Success, or the first error.</returns>
    public Result CanChange(UserId actor, UserId target, IReadOnlyList<RightGrant> before, IReadOnlyList<RightGrant> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var edit = CanEdit(actor, target);
        if (!edit.IsSuccess)
        {
            return edit;
        }

        var existing = before.Select(GrantIdentity.Canonical).ToHashSet(StringComparer.Ordinal);
        foreach (var g in after.Where(g => !existing.Contains(GrantIdentity.Canonical(g))))
        {
            var r = CanGrant(actor, g);
            if (!r.IsSuccess)
            {
                return r;
            }
        }

        return Result.Success();
    }

    /// <summary>Whether <paramref name="granted"/> is at least as restrictive as <paramref name="own"/>.</summary>
    /// <param name="granted">The constraints given.</param>
    /// <param name="own">The actor's effective constraints.</param>
    /// <returns><see langword="true"/> when not weaker.</returns>
    public static bool NotWeaker(GrantConstraints granted, GrantConstraints own)
    {
        ArgumentNullException.ThrowIfNull(granted);
        ArgumentNullException.ThrowIfNull(own);
        return (!own.RequireReason || granted.RequireReason)
            && (!own.RequireFourEyes || granted.RequireFourEyes)
            && (!own.RequireStepUp || granted.RequireStepUp)
            && (own.MaxDuration is not { } d || (granted.MaxDuration is { } gd && gd <= d))
            && (own.MaxLookback is not { } l || (granted.MaxLookback is { } gl && gl <= l))
            && granted.EffectivePtzPriority <= own.EffectivePtzPriority
            && (own.Priorities is not { } p || (granted.Priorities is { } gp && gp.Min >= p.Min && gp.Max <= p.Max))
            && (own.ClientKinds is not { } k || (granted.ClientKinds is { } gk && gk.IsSubsetOf(k)));
    }

    private Error Deny(UserId actor, string permission, string reason)
    {
        RightsLog.EscalationDenied(logger, actor.Value, permission, reason);
        return RightsErrors.EscalationDenied(permission, reason);
    }
}
