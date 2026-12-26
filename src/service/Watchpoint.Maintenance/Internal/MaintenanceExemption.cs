using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Maintenance.Internal;

/// <summary>Who keeps the operation side during the maintenance of the whole site (spec MNT §5.1).</summary>
internal static class MaintenanceExemption
{
    // Who may end a maintenance must not be locked out by it.
    private static readonly PermissionCode[] Permissions =
        [PermissionCode.FromTrusted("operate.duringMaintenance"), PermissionCode.FromTrusted("config.maintenance")];

    /// <summary>Gets whether <paramref name="user"/> keeps access: administrators, and holders of one of the two permissions.</summary>
    public static bool Holds(User user, IRightsEvaluator rights, DateTimeOffset now) =>
        user.Administrator || Permissions.Any(permission => rights.HasPermission(user.Id, permission, now));
}
