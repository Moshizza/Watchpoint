using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Portal.Storage;

namespace Watchpoint.Portal.Accounts;

/// <summary>The signed-in person or service account of a request, read from the database for every request: a lost role counts at once.</summary>
internal sealed record Actor(Guid UserId, string DisplayName, Guid? OrganisationId, OrganisationKind? OrganisationKind, FrozenSet<string> Roles)
{
    public bool IsStaff => OrganisationId is null;

    /// <summary>A program with a token, not a person: it brings orders and does nothing else.</summary>
    public bool IsService { get; init; }

    public bool May(Permission permission) => IsService ? permission == Permission.ImportOrders : Roles.Any(role => Accounts.Roles.Matrix.TryGetValue(role, out var may) && may.Contains(permission));

    /// <summary>Lets an endpoint take the actor as a parameter; the endpoint's permission made sure that there is one.</summary>
    public static ValueTask<Actor?> BindAsync(HttpContext context) => ValueTask.FromResult(context.Features.Get<Actor>());
}

/// <summary>Which organisations a person sees (spec LPT §4). Every query of something that belongs to one starts here.</summary>
internal static class Visibility
{
    public static IQueryable<Organisation> OrganisationsOf(this PortalDbContext db, Actor actor) => actor switch
    {
        { IsStaff: true } => db.Organisations,
        { OrganisationKind: OrganisationKind.Partner } => db.Organisations.Where(o => o.Id == actor.OrganisationId
            || db.PartnerCustomers.Any(p => p.PartnerId == actor.OrganisationId && p.CustomerId == o.Id)),
        _ => db.Organisations.Where(o => o.Id == actor.OrganisationId),
    };

    /// <summary>The accounts a person sees: staff all, the others those of their own organisation, a partner not its customers'.</summary>
    public static IQueryable<PortalUser> UsersOf(this PortalDbContext db, Actor actor) => actor.IsStaff
        ? db.Users.Include(u => u.Roles)
        : db.Users.Include(u => u.Roles).Where(u => u.OrganisationId == actor.OrganisationId);
}
