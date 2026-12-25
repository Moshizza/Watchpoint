using System.Net.Mail;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Notifications;
using Watchpoint.Portal.SignIn;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.Accounts;

internal sealed record OrganisationView(Guid Id, string Kind, string Reference, string Name, bool RequireSecondFactor, bool Disabled, IReadOnlyList<Guid>? Customers);

internal sealed record NewOrganisation(OrganisationKind Kind, string Reference, string Name, bool RequireSecondFactor);

internal sealed record OrganisationChange(string Name, bool RequireSecondFactor, bool Disabled);

internal sealed record UserView(Guid Id, Guid? OrganisationId, string DisplayName, string? Email, string Language, IReadOnlyList<string> Roles, bool SecondFactor, bool Disabled);

internal sealed record NewUser(Guid OrganisationId, string Email, string DisplayName, string Language, IReadOnlyList<string> Roles);

internal sealed record UserChange(string DisplayName, string Language, IReadOnlyList<string> Roles, bool Disabled);

/// <summary>Organisations and accounts (spec LPT §4). What a person cannot see is answered as not found.</summary>
internal sealed class AccountService(PortalDbContext db, UserManager<PortalUser> users, SessionStore sessions, MailQueue mails, TimeProvider time)
{
    private const int PageSize = 100;

    public async Task<IReadOnlyList<OrganisationView>> OrganisationsAsync(Actor actor, Guid? after, CancellationToken ct) =>
        await ViewsAsync(db.OrganisationsOf(actor).Where(o => after == null || o.Id > after).OrderBy(o => o.Id).Take(PageSize), actor, ct);

    public async Task<Outcome<OrganisationView>> OrganisationAsync(Actor actor, Guid id, CancellationToken ct) =>
        await ViewsAsync(db.OrganisationsOf(actor).Where(o => o.Id == id), actor, ct) is [var found] ? found : Problems.NotFound;

    public async Task<Outcome<OrganisationView>> AddOrganisationAsync(Actor actor, NewOrganisation request, CancellationToken ct)
    {
        if (!Enum.IsDefined(request.Kind) || !IsText(request.Reference, 50) || !IsText(request.Name, 200))
        {
            return Problems.Invalid;
        }

        var organisation = new Organisation
        {
            Id = Guid.CreateVersion7(time.GetUtcNow()),
            Kind = request.Kind,
            Reference = request.Reference.Trim(),
            Name = request.Name.Trim(),
            RequireSecondFactor = request.RequireSecondFactor,
            CreatedAt = time.GetUtcNow(),
        };
        db.Organisations.Add(organisation);
        db.Record(time.GetUtcNow(), actor.UserId, "organisation.created", organisation.Id, organisation.Id, new { organisation.Kind, organisation.RequireSecondFactor });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problems.ReferenceInUse;
        }

        return await OrganisationAsync(actor, organisation.Id, ct);
    }

    public async Task<Outcome<OrganisationView>> ChangeOrganisationAsync(Actor actor, Guid id, OrganisationChange request, CancellationToken ct)
    {
        if (!IsText(request.Name, 200))
        {
            return Problems.Invalid;
        }

        if (await db.OrganisationsOf(actor).SingleOrDefaultAsync(o => o.Id == id, ct) is not { } organisation)
        {
            return Problems.NotFound;
        }

        organisation.Name = request.Name.Trim();
        organisation.RequireSecondFactor = request.RequireSecondFactor;
        organisation.DisabledAt = request.Disabled ? organisation.DisabledAt ?? time.GetUtcNow() : null;
        db.Record(time.GetUtcNow(), actor.UserId, "organisation.changed", id, id, new { request.RequireSecondFactor, request.Disabled });
        await db.SaveChangesAsync(ct);
        return await OrganisationAsync(actor, id, ct);
    }

    /// <summary>Puts a customer into the care of a partner, or takes it out.</summary>
    public async Task<Outcome<None>> SetCustomerAsync(Actor actor, Guid partnerId, Guid customerId, bool linked, CancellationToken ct)
    {
        var kinds = await db.OrganisationsOf(actor).Where(o => o.Id == partnerId || o.Id == customerId).ToDictionaryAsync(o => o.Id, o => o.Kind, ct);
        if (!kinds.TryGetValue(partnerId, out var partner) || !kinds.TryGetValue(customerId, out var customer))
        {
            return Problems.NotFound;
        }

        if (partner != OrganisationKind.Partner || customer != OrganisationKind.Customer)
        {
            return Problems.Invalid;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = linked
            ? await db.Database.ExecuteSqlAsync($"INSERT INTO portal.partner_customers (partner_id, customer_id) VALUES ({partnerId}, {customerId}) ON CONFLICT DO NOTHING", ct)
            : await db.PartnerCustomers.Where(p => p.PartnerId == partnerId && p.CustomerId == customerId).ExecuteDeleteAsync(ct);
        if (changed > 0)
        {
            db.Record(time.GetUtcNow(), actor.UserId, linked ? "partner.customerAdded" : "partner.customerRemoved", customerId, partnerId);
            await db.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return default(None);
    }

    public async Task<IReadOnlyList<UserView>> UsersAsync(Actor actor, Guid? organisationId, bool staff, Guid? after, CancellationToken ct) =>
        [.. (await db.UsersOf(actor).AsNoTracking()
            .Where(u => (organisationId == null || u.OrganisationId == organisationId) && (!staff || u.OrganisationId == null) && (after == null || u.Id > after))
            .OrderBy(u => u.Id).Take(PageSize).ToListAsync(ct)).Select(View)];

    /// <summary>Creates an account of a customer or partner and sends the invitation. Staff accounts come from the company's provider.</summary>
    public async Task<Outcome<UserView>> AddUserAsync(Actor actor, NewUser request, CancellationToken ct)
    {
        if (!IsText(request.DisplayName, 200) || !IsLanguage(request.Language) || !IsAddress(request.Email))
        {
            return Problems.Invalid;
        }

        var organisation = await db.OrganisationsOf(actor).SingleOrDefaultAsync(o => o.Id == request.OrganisationId, ct);
        if (organisation is null || !MayWrite(actor, organisation.Id))
        {
            return Problems.NotFound;
        }

        if (!RolesFit(request.Roles, organisation.Kind))
        {
            return Problems.RoleNotAllowed;
        }

        var user = new PortalUser
        {
            Id = Guid.CreateVersion7(time.GetUtcNow()),
            OrganisationId = organisation.Id,
            UserName = request.Email,
            Email = request.Email,
            DisplayName = request.DisplayName.Trim(),
            Language = request.Language,
            CreatedAt = time.GetUtcNow(),
            Roles = [.. request.Roles.Select(role => new UserRole { Role = role })],
        };
        db.Record(time.GetUtcNow(), actor.UserId, "account.created", user.Id, organisation.Id, new { request.Roles });
        try
        {
            // The answer does not say why: an administrator of one customer must not learn that an address has an account at another.
            if (!(await users.CreateAsync(user)).Succeeded)
            {
                return Problems.UserNotCreated;
            }
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problems.UserNotCreated;
        }

        await SendLinkAsync(user, MailKind.Invitation);
        return View(user);
    }

    public async Task<Outcome<UserView>> ChangeUserAsync(Actor actor, Guid id, UserChange request, CancellationToken ct)
    {
        if (!IsText(request.DisplayName, 200) || !IsLanguage(request.Language))
        {
            return Problems.Invalid;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // One change of accounts at a time, so that two administrators cannot take each other's role at the same moment.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(6041)", ct);
        if (await WritableAsync(actor, id, ct) is not { } user)
        {
            return Problems.NotFound;
        }

        var before = user.Roles.Select(r => r.Role).ToHashSet(StringComparer.Ordinal);
        var rolesChange = !before.SetEquals(request.Roles);
        if (!RolesFit(request.Roles, user.Organisation?.Kind, mayBeEmpty: user.OrganisationId is null))
        {
            return Problems.RoleNotAllowed;
        }

        if (id == actor.UserId && (rolesChange || request.Disabled))
        {
            return Problems.OwnAccount;
        }

        if (before.Contains(Roles.StaffAdmin) && (request.Disabled || !request.Roles.Contains(Roles.StaffAdmin))
            && !await db.Users.AnyAsync(u => u.Id != id && u.DisabledAt == null && u.Roles.Any(r => r.Role == Roles.StaffAdmin), ct))
        {
            return Problems.LastAdministrator;
        }

        user.DisplayName = request.DisplayName.Trim();
        user.Language = request.Language;
        user.DisabledAt = request.Disabled ? user.DisabledAt ?? time.GetUtcNow() : null;
        user.Roles.RemoveAll(r => !request.Roles.Contains(r.Role));
        user.Roles.AddRange(request.Roles.Where(role => !before.Contains(role)).Select(role => new UserRole { UserId = id, Role = role }));
        db.Record(time.GetUtcNow(), actor.UserId, "account.changed", id, user.OrganisationId, new { rolesBefore = before.Order(), roles = request.Roles.Order(), request.Disabled });
        await db.SaveChangesAsync(ct);
        if (request.Disabled)
        {
            await sessions.EndAllAsync(id, ct);
        }

        await transaction.CommitAsync(ct);
        return View(user);
    }

    /// <summary>Sends the invitation again.</summary>
    public async Task<Outcome<None>> InviteAsync(Actor actor, Guid id, CancellationToken ct)
    {
        if (await WritableAsync(actor, id, ct) is not { OrganisationId: not null, DisabledAt: null } user)
        {
            return Problems.NotFound;
        }

        db.Record(time.GetUtcNow(), actor.UserId, "account.invited", id, user.OrganisationId);
        await db.SaveChangesAsync(ct);
        await SendLinkAsync(user, MailKind.Invitation);
        return default(None);
    }

    /// <summary>For somebody who lost the app and the recovery codes: the next sign-in sets up a new second factor.</summary>
    public async Task<Outcome<None>> ResetSecondFactorAsync(Actor actor, Guid id, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await WritableAsync(actor, id, ct) is not { OrganisationId: not null } user)
        {
            return Problems.NotFound;
        }

        if (id == actor.UserId)
        {
            return Problems.OwnAccount;
        }

        user.TwoFactorEnabled = false;
        user.AuthenticatorSecret = null;
        user.RecoveryCodes = [];
        db.Record(time.GetUtcNow(), actor.UserId, "account.secondFactorReset", id, user.OrganisationId);
        await db.SaveChangesAsync(ct);
        await sessions.EndAllAsync(id, ct);
        await transaction.CommitAsync(ct);
        return default(None);
    }

    /// <summary>Sends a link for a new password when the address has an account that can use one. The caller learns nothing.</summary>
    public async Task ForgottenAsync(string email, CancellationToken ct)
    {
        var name = users.NormalizeName(email);
        var user = await db.Users.SingleOrDefaultAsync(
            u => u.NormalizedUserName == name && u.OrganisationId != null && u.DisabledAt == null && u.Organisation!.DisabledAt == null, ct);
        if (user is not null)
        {
            await SendLinkAsync(user, MailKind.PasswordForgotten);
        }
    }

    // Behind the #: a browser does not send this part to a server, so the token is in no log on the way.
    private async Task SendLinkAsync(PortalUser user, MailKind kind) => mails.Send(
        kind, user.Language, user.Email!, $"/set-password#user={user.Id}&token={Uri.EscapeDataString(await users.GeneratePasswordResetTokenAsync(user))}");

    private async Task<PortalUser?> WritableAsync(Actor actor, Guid id, CancellationToken ct) =>
        await db.UsersOf(actor).Include(u => u.Organisation).SingleOrDefaultAsync(u => u.Id == id, ct) is { } user && MayWrite(actor, user.OrganisationId) ? user : null;

    // Sales writes the accounts of customers and partners, staff.admin those of the staff, the others those of their own organisation.
    private static bool MayWrite(Actor actor, Guid? organisationId) => organisationId is null
        ? actor.IsStaff && actor.May(Permission.WriteStaff)
        : actor.May(Permission.WriteUsers) && (actor.IsStaff || actor.OrganisationId == organisationId);

    private async Task<IReadOnlyList<OrganisationView>> ViewsAsync(IQueryable<Organisation> query, Actor actor, CancellationToken ct)
    {
        // Who else looks after a customer is not a partner's business: only its own list of customers is shown.
        var rows = await query.Select(o => new
        {
            Organisation = o,
            Customers = db.PartnerCustomers.Where(p => p.PartnerId == o.Id).Select(p => p.CustomerId).ToList(),
        }).AsNoTracking().ToListAsync(ct);
        return [.. rows.Select(r => new OrganisationView(
            r.Organisation.Id,
            r.Organisation.Kind == OrganisationKind.Partner ? "partner" : "customer",
            r.Organisation.Reference,
            r.Organisation.Name,
            r.Organisation.RequireSecondFactor,
            r.Organisation.DisabledAt is not null,
            r.Organisation.Kind == OrganisationKind.Partner && (actor.IsStaff || actor.OrganisationId == r.Organisation.Id) ? r.Customers : null))];
    }

    private static UserView View(PortalUser user) => new(
        user.Id, user.OrganisationId, user.DisplayName, user.Email, user.Language, [.. user.Roles.Select(r => r.Role).Order(StringComparer.Ordinal)], user.TwoFactorEnabled, user.DisabledAt is not null);

    private static bool RolesFit(IReadOnlyList<string> roles, OrganisationKind? kind, bool mayBeEmpty = false) =>
        (mayBeEmpty || roles.Count > 0) && roles.Distinct(StringComparer.Ordinal).Count() == roles.Count && roles.All(role => Roles.Fits(role, kind));

    private static bool IsText(string value, int longest) => value.Length <= longest && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool IsLanguage(string language) => MailTexts.Languages.Contains(language);

    private static bool IsAddress(string email) => email.Length <= 254 && MailAddress.TryCreate(email, out var address) && address.Address == email;
}
