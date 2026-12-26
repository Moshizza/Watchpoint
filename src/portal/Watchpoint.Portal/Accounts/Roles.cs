using System.Collections.Frozen;

namespace Watchpoint.Portal.Accounts;

/// <summary>What a person may do (spec LPT §4). Which organisations it covers is <see cref="Visibility"/>'s question.</summary>
internal enum Permission
{
    ReadOrganisations,
    WriteOrganisations,
    ReadUsers,
    WriteUsers,
    WriteStaff,
    ReadOrders,
    WriteOrders,
    ImportOrders,
    ReadSites,
    ReadLicences,
    ReadRequests,
    CreateRequests,
    ReviewRequests,
    IssueLicences,
    ReadReports,
    WriteSettings,
    ReadAudit,
}

/// <summary>The roles and the matrix of their permissions (spec LPT §4).</summary>
internal static class Roles
{
    public const string CustomerAdmin = "customer.admin";
    public const string CustomerUser = "customer.user";
    public const string PartnerAdmin = "partner.admin";
    public const string PartnerUser = "partner.user";
    public const string StaffSales = "staff.sales";
    public const string StaffLicensing = "staff.licensing";
    public const string StaffAdmin = "staff.admin";
    public const string StaffViewer = "staff.viewer";

    private static readonly Permission[] _customer = [Permission.ReadSites, Permission.ReadLicences, Permission.ReadRequests, Permission.CreateRequests];
    private static readonly Permission[] _partner = [.. _customer, Permission.ReadOrganisations, Permission.ReadOrders];
    private static readonly Permission[] _staff =
        [Permission.ReadOrganisations, Permission.ReadOrders, Permission.ReadSites, Permission.ReadLicences, Permission.ReadRequests, Permission.ReadReports];

    /// <summary>What each role may do.</summary>
    public static FrozenDictionary<string, FrozenSet<Permission>> Matrix { get; } = new Dictionary<string, Permission[]>
    {
        [CustomerAdmin] = [.. _customer, Permission.ReadUsers, Permission.WriteUsers],
        [CustomerUser] = _customer,
        [PartnerAdmin] = [.. _partner, Permission.ReadUsers, Permission.WriteUsers],
        [PartnerUser] = _partner,
        [StaffSales] = [.. _staff, Permission.WriteOrganisations, Permission.ReadUsers, Permission.WriteUsers, Permission.WriteOrders, Permission.ImportOrders],
        [StaffLicensing] = [.. _staff, Permission.ReviewRequests, Permission.IssueLicences],
        [StaffAdmin] = [.. _staff, Permission.ReadUsers, Permission.WriteStaff, Permission.WriteSettings, Permission.ReadAudit],
        [StaffViewer] = _staff,
    }.ToFrozenDictionary(role => role.Key, role => role.Value.ToFrozenSet(), StringComparer.Ordinal);

    /// <summary>The roles that may review requests.</summary>
    public static IReadOnlyList<string> Reviewers { get; } = [.. Matrix.Where(role => role.Value.Contains(Permission.ReviewRequests)).Select(role => role.Key)];

    /// <summary>Whether a person of this kind of organisation (<see langword="null"/>: the company's staff) can have the role.</summary>
    public static bool Fits(string role, OrganisationKind? kind) => Matrix.ContainsKey(role) && role.StartsWith(
        kind switch
        {
            OrganisationKind.Customer => "customer.",
            OrganisationKind.Partner => "partner.",
            _ => "staff.",
        },
        StringComparison.Ordinal);
}
