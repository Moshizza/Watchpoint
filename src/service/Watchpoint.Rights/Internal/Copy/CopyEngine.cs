using System.Globalization;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Catalogue;
using Watchpoint.Rights.Internal.Escalation;
using Watchpoint.Rights.Internal.Evaluation;

namespace Watchpoint.Rights.Internal.Copy;

/// <summary>What a copy does to one included target, beyond its preview.</summary>
/// <param name="Grants">The target's new grant list (when the grants change).</param>
/// <param name="Update">The user fields to write (when they change).</param>
/// <param name="JoinGroups">Groups the target joins.</param>
/// <param name="LeaveGroups">Groups the target leaves.</param>
internal sealed record TargetPlan(IReadOnlyList<RightGrant>? Grants, UserUpdate? Update, IReadOnlyList<UserGroupId> JoinGroups, IReadOnlyList<UserGroupId> LeaveGroups);

/// <summary>The pure parts of the rights copy (spec RGT §8.1 steps 4–6, §8.2): grant lists per mode, diffs, fields, warnings, comparison.</summary>
internal static class CopyEngine
{
    /// <summary>The target's grants after the copy (step 4). Existing grants identical to a copied one are kept untouched.</summary>
    /// <param name="existing">The target's grants.</param>
    /// <param name="copied">The translated source grants for this target.</param>
    /// <param name="mode">The mode.</param>
    /// <param name="keepManual">Replace mode: manual grants matching these patterns are kept.</param>
    /// <param name="catalogue">The catalogue (pattern matching).</param>
    /// <param name="identity">The grant identity (default <see cref="GrantIdentity.Canonical"/>; a preview passes its <see cref="IdentityCache"/>).</param>
    /// <returns>The new list.</returns>
    public static IReadOnlyList<RightGrant> Combine(IReadOnlyList<RightGrant> existing, IReadOnlyList<RightGrant> copied, CopyMode mode,
        IReadOnlyList<PermissionCode>? keepManual, IPermissionCatalogue catalogue, Func<RightGrant, string>? identity = null)
    {
        var id = identity ?? GrantIdentity.Canonical;
        var copiedIds = copied.Select(id).ToHashSet(StringComparer.Ordinal);
        var existingIds = existing.Select(id).ToHashSet(StringComparer.Ordinal);
        return mode switch
        {
            CopyMode.Replace => [.. existing.Where(e => copiedIds.Contains(id(e))
                    || (e.Source is GrantSource.Manual && keepManual?.Any(p => catalogue.Matches(p, e.Permission)) == true)),
                .. copied.Where(c => !existingIds.Contains(id(c)))],
            CopyMode.Merge => [.. existing, .. copied.Where(c => !existingIds.Contains(id(c)))],
            _ => [.. existing.Where(e => !copiedIds.Contains(id(e)))],
        };
    }

    /// <summary>
    /// The grant changes from <paramref name="before"/> to <paramref name="after"/>: grants matched by identity are unchanged;
    /// a removed and an added grant with the same permission and scope are one change; the rest are added or removed.
    /// </summary>
    /// <param name="before">The grants before.</param>
    /// <param name="after">The grants after.</param>
    /// <param name="identity">The grant identity (default <see cref="GrantIdentity.Canonical"/>).</param>
    /// <returns>The changes, by permission.</returns>
    public static IReadOnlyList<GrantDiff> Diff(IReadOnlyList<RightGrant> before, IReadOnlyList<RightGrant> after, Func<RightGrant, string>? identity = null)
    {
        var id = identity ?? GrantIdentity.Canonical;
        var beforeIds = before.Select(id).ToHashSet(StringComparer.Ordinal);
        var afterIds = after.Select(id).ToHashSet(StringComparer.Ordinal);
        var removed = before.Where(b => !afterIds.Contains(id(b))).ToList();
        var added = after.Where(a => !beforeIds.Contains(id(a))).ToList();
        var diffs = new List<GrantDiff>();
        foreach (var a in added)
        {
            var match = removed.FindIndex(r => r.Permission == a.Permission && GrantIdentity.CanonicalScope(r.Scope) == GrantIdentity.CanonicalScope(a.Scope));
            if (match >= 0)
            {
                diffs.Add(new GrantDiff(DiffKind.Changed, removed[match], a));
                removed.RemoveAt(match);
            }
            else
            {
                diffs.Add(new GrantDiff(DiffKind.Added, null, a));
            }
        }

        diffs.AddRange(removed.Select(r => new GrantDiff(DiffKind.Removed, r, null)));
        return [.. diffs.OrderBy(d => (d.After ?? d.Before)!.Permission.Value, StringComparer.Ordinal).ThenBy(d => d.Kind)];
    }

    /// <summary>The field changes and the update to write (step 5): sets by union/difference, scalars copied on Replace and Merge.</summary>
    /// <param name="source">The source user.</param>
    /// <param name="target">The target user.</param>
    /// <param name="sourceGroups">The source's groups.</param>
    /// <param name="targetGroups">The target's groups.</param>
    /// <param name="what">What is copied.</param>
    /// <param name="mode">The mode.</param>
    /// <returns>The diffs, the update (or <see langword="null"/>) and the groups to join and leave.</returns>
    public static (IReadOnlyList<FieldDiff> Diffs, UserUpdate? Update, IReadOnlyList<UserGroupId> Join, IReadOnlyList<UserGroupId> Leave) Fields(CopyUser source,
        CopyUser target, IReadOnlySet<UserGroupId> sourceGroups, IReadOnlySet<UserGroupId> targetGroups, CopyWhat what, CopyMode mode)
    {
        var diffs = new List<FieldDiff>();
        var update = new UserUpdate();
        var changed = false;
        if (what.HasFlag(CopyWhat.ClientAccess))
        {
            var next = SetOp(target.AllowedClients, source.AllowedClients, mode);
            if (!next.SetEquals(target.AllowedClients))
            {
                diffs.Add(new FieldDiff("clientAccess", Text(target.AllowedClients), Text(next)));
                update = update with { AllowedClients = next };
                changed = true;
            }
        }

        if (what.HasFlag(CopyWhat.Workstations))
        {
            var current = target.Workstations.ToHashSet(StringComparer.Ordinal);
            var next = SetOp(current, source.Workstations.ToHashSet(StringComparer.Ordinal), mode);
            if (!next.SetEquals(current))
            {
                diffs.Add(new FieldDiff("workstations", Text(current), Text(next)));
                update = update with { AllowedWorkstations = [.. next.Order(StringComparer.Ordinal)] };
                changed = true;
            }
        }

        if (what.HasFlag(CopyWhat.SessionPolicy) && mode != CopyMode.Remove && source.SessionPolicy != target.SessionPolicy)
        {
            diffs.Add(new FieldDiff("sessionPolicy", Text(target.SessionPolicy), Text(source.SessionPolicy)));
            update = update with { SessionPolicy = source.SessionPolicy };
            changed = true;
        }

        if (what.HasFlag(CopyWhat.Language) && mode != CopyMode.Remove && !string.Equals(source.Language, target.Language, StringComparison.Ordinal))
        {
            diffs.Add(new FieldDiff("language", target.Language, source.Language));
            update = update with { Language = source.Language };
            changed = true;
        }

        if (what.HasFlag(CopyWhat.MfaPolicy) && mode != CopyMode.Remove && source.Mfa != target.Mfa)
        {
            diffs.Add(new FieldDiff("mfaPolicy", target.Mfa.ToString(), source.Mfa.ToString()));
            update = update with { Mfa = source.Mfa };
            changed = true;
        }

        IReadOnlyList<UserGroupId> join = [], leave = [];
        if (what.HasFlag(CopyWhat.GroupMemberships))
        {
            var next = SetOp(targetGroups, sourceGroups, mode);
            join = [.. next.Except(targetGroups).OrderBy(g => g.Value)];
            leave = [.. targetGroups.Except(next).OrderBy(g => g.Value)];
            if (join.Count > 0 || leave.Count > 0)
            {
                diffs.Add(new FieldDiff("groups", Text(targetGroups.Select(g => g.Value)), Text(next.Select(g => g.Value))));
            }
        }

        return (diffs, changed ? update : null, join, leave);
    }

    /// <summary>The warnings of a preview (step 6).</summary>
    /// <param name="included">The included targets.</param>
    /// <param name="catalogue">The catalogue.</param>
    /// <returns>The warnings, by code then arguments.</returns>
    public static IReadOnlyList<Problem> Warnings(IReadOnlyList<TargetPreview> included, IPermissionCatalogue catalogue)
    {
        var access = new PermissionCatalogueAccess(catalogue);
        var flags = new Dictionary<string, (bool Sensitive, bool Configuration)>(StringComparer.Ordinal);
        (bool Sensitive, bool Configuration) Flags(PermissionCode permission)
        {
            if (!flags.TryGetValue(permission.Value, out var f))
            {
                var definitions = access.Expand(permission).ToList();
                f = (definitions.Any(d => d.Sensitive), definitions.Any(d => d.Code.Value.StartsWith("config.", StringComparison.Ordinal)));
                flags[permission.Value] = f;
            }

            return f;
        }

        var warnings = new List<Problem>();
        var gained = included.SelectMany(t => t.Grants.Where(g => g.Kind != DiffKind.Removed).Select(g => (t.User, Grant: g.After!))).ToList();
        foreach (var group in gained.Where(g => Flags(g.Grant.Permission).Sensitive).GroupBy(g => g.Grant.Permission.Value, StringComparer.Ordinal))
        {
            warnings.Add(Warning(RightsErrors.CopyWarningSensitiveGainedCode, ("permission", group.Key), ("count", group.Select(g => g.User).Distinct().Count())));
        }

        var configuration = gained.Where(g => Flags(g.Grant.Permission).Configuration).Select(g => g.User).Distinct().Count();
        if (configuration > 0)
        {
            warnings.Add(Warning(RightsErrors.CopyWarningConfigurationGainedCode, ("count", configuration)));
        }

        var relaxed = included.SelectMany(t => t.Grants.Where(g => g.Kind == DiffKind.Changed)
            .SelectMany(g => Relaxed(g.Before!.Constraints, g.After!.Constraints).Select(c => (t.User, Permission: g.After!.Permission.Value, Constraint: c))));
        foreach (var group in relaxed.GroupBy(r => (r.Permission, r.Constraint)))
        {
            warnings.Add(Warning(RightsErrors.CopyWarningConstraintsRelaxedCode, ("permission", group.Key.Permission), ("constraint", group.Key.Constraint),
                ("count", group.Select(g => g.User).Distinct().Count())));
        }

        var unchanged = included.Count(t => !t.HasChanges);
        if (unchanged > 0)
        {
            warnings.Add(Warning(RightsErrors.CopyWarningNoChangeCode, ("count", unchanged)));
        }

        return warnings;
    }

    /// <summary>The constraint kinds weaker in <paramref name="after"/> than in <paramref name="before"/>.</summary>
    /// <param name="before">The constraints before.</param>
    /// <param name="after">The constraints after.</param>
    /// <returns>The relaxed constraint kinds.</returns>
    public static IEnumerable<string> Relaxed(GrantConstraints before, GrantConstraints after)
    {
        foreach (var kind in Enum.GetValues<ConstraintKind>())
        {
            var b = Only(before, kind);
            if (b != GrantConstraints.None && !EscalationGuard.NotWeaker(Only(after, kind), b))
            {
                yield return kind.ToString();
            }
        }
    }

    /// <summary>Compares two users' grants grouped by family (spec RGT §8.2).</summary>
    /// <param name="a">The first user's grants.</param>
    /// <param name="b">The second user's grants.</param>
    /// <param name="catalogue">The catalogue (families).</param>
    /// <returns>The families, by name.</returns>
    public static IReadOnlyList<FamilyComparison> Compare(IReadOnlyList<RightGrant> a, IReadOnlyList<RightGrant> b, IPermissionCatalogue catalogue)
    {
        var access = new PermissionCatalogueAccess(catalogue);
        var permissions = a.Concat(b).Select(g => g.Permission).Distinct().ToList();
        var rows = permissions.Select(p =>
        {
            var ga = a.Where(g => g.Permission == p).ToList();
            var gb = b.Where(g => g.Permission == p).ToList();
            var kind = ga.Count == 0 ? ComparisonKind.OnlyInB
                : gb.Count == 0 ? ComparisonKind.OnlyInA
                : ga.Select(GrantIdentity.Canonical).ToHashSet(StringComparer.Ordinal).SetEquals(gb.Select(GrantIdentity.Canonical)) ? ComparisonKind.Identical
                : ComparisonKind.Different;
            var families = access.Expand(p).Select(d => d.Family).Distinct(StringComparer.Ordinal).ToList();
            return (Family: families.Count == 1 ? families[0] : "*", Row: new PermissionComparison(p, kind, ga, gb));
        });
        return [.. rows.GroupBy(r => r.Family, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new FamilyComparison(g.Key, [.. g.Select(r => r.Row).OrderBy(r => r.Permission.Value, StringComparer.Ordinal)]))];
    }

    /// <summary>The field differences of two users (<see cref="FieldDiff.Before"/> = A).</summary>
    /// <param name="a">The first user.</param>
    /// <param name="b">The second user.</param>
    /// <param name="groupsA">The first user's groups.</param>
    /// <param name="groupsB">The second user's groups.</param>
    /// <returns>The differences.</returns>
    public static IReadOnlyList<FieldDiff> CompareFields(CopyUser a, CopyUser b, IReadOnlySet<UserGroupId> groupsA, IReadOnlySet<UserGroupId> groupsB)
    {
        var all = CopyWhat.ClientAccess | CopyWhat.Workstations | CopyWhat.SessionPolicy | CopyWhat.GroupMemberships | CopyWhat.Language | CopyWhat.MfaPolicy;
        return Fields(b, a, groupsB, groupsA, all, CopyMode.Replace).Diffs;
    }

    /// <summary>A fingerprint of a target's rights and fields (stale preview detection).</summary>
    /// <param name="grants">The target's grants.</param>
    /// <param name="user">The target.</param>
    /// <param name="groups">The target's groups.</param>
    /// <returns>The fingerprint.</returns>
    public static string Fingerprint(IReadOnlyList<RightGrant> grants, CopyUser? user, IEnumerable<UserGroupId> groups) =>
        string.Join('\n', grants.Select(g => g.Id.Value.ToString("N") + GrantIdentity.Canonical(g)).Order(StringComparer.Ordinal))
        + "|" + (user?.Version.ToString(CultureInfo.InvariantCulture) ?? "-") + "|" + string.Join(',', groups.Select(g => g.Value.ToString("N")).Order(StringComparer.Ordinal));

    private static Problem Warning(string code, params (string Key, object? Value)[] args) =>
        new(ProblemSeverity.Warning, code, args.ToDictionary(a => a.Key, a => a.Value), null, null, []);

    private static GrantConstraints Only(GrantConstraints c, ConstraintKind kind) => kind switch
    {
        ConstraintKind.RequireReason => new(RequireReason: c.RequireReason),
        ConstraintKind.RequireFourEyes => new(RequireFourEyes: c.RequireFourEyes),
        ConstraintKind.RequireStepUp => new(RequireStepUp: c.RequireStepUp),
        ConstraintKind.MaxDuration => new(MaxDuration: c.MaxDuration),
        ConstraintKind.PriorityRange => new(Priorities: c.Priorities),
        ConstraintKind.ClientKinds => new(ClientKinds: c.ClientKinds),
        ConstraintKind.MaxLookback => new(MaxLookback: c.MaxLookback),
        ConstraintKind.PtzPriority => new(PtzPriority: c.PtzPriority),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown constraint."),
    };

    private static HashSet<T> SetOp<T>(IReadOnlySet<T> target, IReadOnlySet<T> source, CopyMode mode)
    {
        var next = mode == CopyMode.Replace ? new HashSet<T>(source) : new HashSet<T>(target);
        if (mode == CopyMode.Merge)
        {
            next.UnionWith(source);
        }
        else if (mode == CopyMode.Remove)
        {
            next.ExceptWith(source);
        }

        return next;
    }

    private static string Text<T>(IEnumerable<T> values) => string.Join(',', values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal));

    private static string Text(SessionPolicy p) => string.Create(CultureInfo.InvariantCulture,
        $"maxSessions={p.MaxConcurrentSessions};idleLock={p.IdleLock.TotalSeconds}s;maxLength={p.MaxSessionLength.TotalSeconds}s");
}

/// <summary>Grant identities computed once per grant instance (a preview computes each many times).</summary>
internal sealed class IdentityCache
{
    private readonly Dictionary<RightGrant, string> _keys = new(ReferenceEqualityComparer.Instance);

    /// <summary>The identity of a grant.</summary>
    /// <param name="grant">The grant.</param>
    /// <returns>Its canonical identity.</returns>
    public string Of(RightGrant grant)
    {
        if (!_keys.TryGetValue(grant, out var key))
        {
            key = GrantIdentity.Canonical(grant);
            _keys[grant] = key;
        }

        return key;
    }

    /// <summary>Records that <paramref name="copy"/> has the identity of <paramref name="original"/> (only id or user differ).</summary>
    /// <param name="copy">The copy.</param>
    /// <param name="original">The original.</param>
    /// <returns>The copy.</returns>
    public RightGrant Same(RightGrant copy, RightGrant original)
    {
        _keys[copy] = Of(original);
        return copy;
    }
}
