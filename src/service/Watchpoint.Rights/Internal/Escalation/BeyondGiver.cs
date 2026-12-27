using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Rights.Internal.Escalation;

/// <summary>Why a grant is in the list of <see cref="BeyondGiver"/>.</summary>
internal enum BeyondGiverKind
{
    /// <summary>The giver could not give it now.</summary>
    BeyondGiver,

    /// <summary>The giver no longer exists.</summary>
    GiverGone,

    /// <summary>The service gave it (a directory mapping, or no giver at all): there is nobody to compare it with.</summary>
    Service,
}

/// <summary>One grant of the list.</summary>
/// <param name="Grant">The grant.</param>
/// <param name="Reason">Why its giver could not give it now (spec RGT §10); <see langword="null"/> for the other kinds.</param>
internal sealed record BeyondGiverEntry(RightGrant Grant, string? Reason);

/// <summary>A page of the list, and how many grants of each kind there are.</summary>
/// <param name="Page">The page.</param>
/// <param name="Totals">The numbers, with the same user filter.</param>
internal sealed record BeyondGiverResult(Page<BeyondGiverEntry> Page, IReadOnlyDictionary<BeyondGiverKind, int> Totals);

/// <summary>
/// The grants that go beyond what their giver has now (spec RGT §10.1): the <see cref="EscalationGuard"/> judges each grant as if its giver gave it today, so the list
/// and a change of rights cannot say different things. It only reads: such a grant is not wrong, and nothing is taken away.
/// </summary>
internal sealed class BeyondGiver(IGrantStore grants, EscalationGuard guard)
{
    private const int CursorVersion = 1;

    /// <summary>Lists the grants of one kind, by the user who has them.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="user">Only the grants of this user, or <see langword="null"/> for all.</param>
    /// <param name="page">The page.</param>
    /// <returns>The page, or <c>common.cursor.invalid</c>.</returns>
    public Result<BeyondGiverResult> List(BeyondGiverKind kind, UserId? user, PageRequest page)
    {
        ArgumentNullException.ThrowIfNull(page);
        (Guid User, Guid Grant) after = default;
        if (page.Cursor is { } cursor)
        {
            if (!CursorCodec.Decode(cursor, CursorVersion).TryGetValue(out var place, out var error))
            {
                return error;
            }

            if (place.KeyValues is not [var key] || !key.TryGetGuid(out var last))
            {
                return CommonErrors.CursorInvalid();
            }

            after = (last, place.LastId);
        }

        // Many grants have the same giver: what each one has is read once.
        var givers = new Dictionary<UserId, EscalationGuard.Giver>();
        var totals = Enum.GetValues<BeyondGiverKind>().ToDictionary(k => k, _ => 0);
        var found = new List<BeyondGiverEntry>();
        foreach (var grant in (user is { } one ? [one] : grants.GetUsers()).SelectMany(grants.GetGrants))
        {
            if (Judge(grant, givers) is not { } judged)
            {
                continue;
            }

            totals[judged.Kind]++;
            if (judged.Kind == kind && Place(grant).CompareTo(after) > 0)
            {
                found.Add(new BeyondGiverEntry(grant, judged.Reason));
            }
        }

        var items = found.OrderBy(e => Place(e.Grant)).Take(page.Limit).ToList();
        var next = found.Count > items.Count ? CursorCodec.Encode(CursorVersion, [items[^1].Grant.User.Value], items[^1].Grant.Id.Value) : null;
        return new BeyondGiverResult(new Page<BeyondGiverEntry>(items, next), totals);
    }

    private static (Guid User, Guid Grant) Place(RightGrant grant) => (grant.User.Value, grant.Id.Value);

    private (BeyondGiverKind Kind, string? Reason)? Judge(RightGrant grant, Dictionary<UserId, EscalationGuard.Giver> givers)
    {
        if (grant.Source is GrantSource.DirectoryMapping || grant.CreatedBy == default)
        {
            return (BeyondGiverKind.Service, null);
        }

        if (!givers.TryGetValue(grant.CreatedBy, out var giver))
        {
            givers[grant.CreatedBy] = giver = guard.For(grant.CreatedBy);
        }

        return !giver.Exists ? (BeyondGiverKind.GiverGone, null) : giver.Refusal(grant) is { } reason ? (BeyondGiverKind.BeyondGiver, reason) : null;
    }
}
