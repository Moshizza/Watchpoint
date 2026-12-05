using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Maintenance.Internal;

/// <summary>Computes who would be locked out and what still runs for a prospective or active maintenance period (spec MNT §4, §5.1).</summary>
internal sealed class ImpactCalculator(
    ISessionRegistry sessions,
    IUserDirectory users,
    IRightsEvaluator rights,
    IRegistryReader registry)
{
    private const string OperateDuringMaintenance = "operate.duringMaintenance";

    private static readonly IReadOnlyList<string> StillRunningKeys =
        ["maintenance.stillRunning.connections", "maintenance.stillRunning.events", "maintenance.stillRunning.history", "maintenance.stillRunning.alarms"];

    /// <summary>Calculates the impact of a (prospective or active) period over <paramref name="scope"/>.</summary>
    public MaintenanceImpact Calculate(MaintenanceScope scope, DateTimeOffset now)
    {
        var devicesAffected = CountDevices(scope);

        if (!scope.WholeSite)
        {
            // Location mode never closes a session (spec MNT §5.1 point 5): only visible scope narrows.
            return new MaintenanceImpact(0, [], [], devicesAffected, OpenAlarmsAffected: 0, StillRunningKeys, ConfirmationToken: "");
        }

        var lockedOut = new Dictionary<UserId, string>();
        var keepingAccess = new Dictionary<UserId, string>();

        foreach (var session in sessions.ListActive(new SessionQuery()))
        {
            if (session.Side != SessionSide.Operation || lockedOut.ContainsKey(session.UserId) || keepingAccess.ContainsKey(session.UserId))
            {
                continue;
            }

            if (!users.Get(session.UserId).TryGetValue(out var user, out _))
            {
                continue;
            }

            if (IsExempt(user, now))
            {
                keepingAccess[session.UserId] = user.DisplayName;
            }
            else
            {
                lockedOut[session.UserId] = user.DisplayName;
            }
        }

        var sessionsToClose = sessions.ListActive(new SessionQuery()).Count(s => s.Side == SessionSide.Operation && lockedOut.ContainsKey(s.UserId));

        return new MaintenanceImpact(
            sessionsToClose,
            [.. lockedOut.Select(kv => new ImpactedUser(kv.Key, kv.Value))],
            [.. keepingAccess.Select(kv => new ImpactedUser(kv.Key, kv.Value))],
            devicesAffected,
            OpenAlarmsAffected: 0, // ALM not built yet (M4+): no open-alarm source to count against.
            StillRunningKeys,
            ConfirmationToken: "");
    }

    /// <summary>Gets whether <paramref name="user"/> is exempt from the operation gate (spec MNT §5.1).</summary>
    public bool IsExempt(User user, DateTimeOffset now) =>
        user.Administrator || rights.HasPermission(user.Id, PermissionCode.FromTrusted(OperateDuringMaintenance), now);

    private int CountDevices(MaintenanceScope scope)
    {
        var query = new DeviceQuery(LocationsSubtree: scope.WholeSite ? null : scope.Locations);
        var count = 0;
        string? cursor = null;
        do
        {
            var page = registry.QueryDevices(query, new PageRequest(PageRequest.MaxLimit, cursor));
            count += page.Items.Count;
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return count;
    }
}
