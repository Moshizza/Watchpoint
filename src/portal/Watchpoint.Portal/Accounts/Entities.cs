using Microsoft.AspNetCore.Identity;

namespace Watchpoint.Portal.Accounts;

internal enum OrganisationKind
{
    Customer,
    Partner,
}

/// <summary>A customer or a partner. The company itself is not one: its staff has no organisation.</summary>
internal sealed class Organisation
{
    public Guid Id { get; init; }

    public required OrganisationKind Kind { get; init; }

    /// <summary>The company's number for it, e.g. <c>C-0456</c>; it is the customer or partner id in a licence.</summary>
    public required string Reference { get; init; }

    public required string Name { get; set; }

    /// <summary>A customer may ask a second factor of all its users; partners and staff always need one.</summary>
    public bool RequireSecondFactor { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? DisabledAt { get; set; }
}

/// <summary>A partner looks after a customer.</summary>
internal sealed class PartnerCustomer
{
    public Guid PartnerId { get; init; }

    public Guid CustomerId { get; init; }
}

/// <summary>A person. Staff has no organisation and no password: it signs in with the company's provider.</summary>
internal sealed class PortalUser : IdentityUser<Guid>
{
    public Guid? OrganisationId { get; init; }

    public Organisation? Organisation { get; init; }

    public required string DisplayName { get; set; }

    /// <summary><c>en</c>, <c>fr</c> or <c>ar</c>.</summary>
    public required string Language { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? DisabledAt { get; set; }

    /// <summary>The secret of the authenticator app, encrypted; it counts once <see cref="IdentityUser{TKey}.TwoFactorEnabled"/> is set.</summary>
    public byte[]? AuthenticatorSecret { get; set; }

    /// <summary>The time step of the last accepted code: no code is accepted twice.</summary>
    public long AuthenticatorStep { get; set; }

    /// <summary>SHA-256 of the recovery codes that are left.</summary>
    public List<byte[]> RecoveryCodes { get; set; } = [];

    /// <summary>When the links of the last 24 hours were sent to this person.</summary>
    public List<DateTimeOffset> LinksSentAt { get; set; } = [];

    /// <summary>Whether an administrator gets an e-mail before a licence of a site ends.</summary>
    public bool RenewalMails { get; set; } = true;

    /// <summary>Whether the person gets an e-mail when a licence is ready.</summary>
    public bool LicenceMails { get; set; } = true;

    public List<UserRole> Roles { get; init; } = [];
}

internal sealed class UserRole
{
    public Guid UserId { get; init; }

    public required string Role { get; init; }
}
