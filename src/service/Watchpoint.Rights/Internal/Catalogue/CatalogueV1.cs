using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Rights.Internal.Catalogue;

/// <summary>The explicit permissions of catalogue v1 (spec RGT §4.1); command permissions are generated.</summary>
internal static class CatalogueV1
{
    private static readonly IReadOnlySet<ConstraintKind> NoConstraints = new HashSet<ConstraintKind>();

    public static IEnumerable<PermissionDefinition> Definitions()
    {
        foreach (var code in new[] { "operate.devices.view", "operate.personalData.view", "operate.history.view", "operate.events.view", "operate.events.export" })
        {
            yield return Def(code, "operation.devices", "rights", PermissionScopeKind.Devices, sensitive: code == "operate.personalData.view");
        }

        yield return Def("operate.notes.create", "operation.devices", "rights", PermissionScopeKind.Locations);

        yield return Def("alarms.view", "operation.alarms", "alarms", PermissionScopeKind.Devices, [ConstraintKind.PriorityRange]);
        foreach (var code in new[] { "alarms.acknowledge", "alarms.comment", "alarms.transfer", "alarms.close", "alarms.closeWithoutReport" })
        {
            yield return Def(code, "operation.alarms", "alarms", PermissionScopeKind.Devices, [ConstraintKind.PriorityRange], sensitive: code == "alarms.closeWithoutReport");
        }

        yield return Def("alarms.shelve", "operation.alarms", "alarms", PermissionScopeKind.Devices, [ConstraintKind.MaxDuration, ConstraintKind.PriorityRange]);
        yield return Def("alarms.mute", "operation.alarms", "alarms", PermissionScopeKind.None);
        yield return Def("admin.systemEvents.view", "operation.alarms", "alarms", PermissionScopeKind.System);
        yield return Def("operate.notifications.subscribe", "operation.alarms", "notifications", PermissionScopeKind.None);

        foreach (var code in new[] { "commands.approve", "commands.viewAll", "commands.cancelAny" })
        {
            yield return Def(code, "operation.commands", "commands", PermissionScopeKind.Devices);
        }

        yield return Def("commands.priority.critical", "operation.commands", "commands", PermissionScopeKind.None, sensitive: true);

        foreach (var code in new[] { "video.live", "video.playback", "video.ptz", "video.export" })
        {
            yield return Def(code, "operation.video", "video", PermissionScopeKind.Devices,
                code switch { "video.playback" => [ConstraintKind.MaxLookback], "video.ptz" => [ConstraintKind.PtzPriority], "video.export" => [ConstraintKind.RequireReason, ConstraintKind.RequireFourEyes, ConstraintKind.RequireStepUp], _ => null }, sensitive: code == "video.export");
        }

        foreach (var code in new[] { "automations.view", "automations.run", "automations.control" })
        {
            yield return Def(code, "operation.automations", "automations", PermissionScopeKind.Locations);
        }

        yield return Def("automations.answer", "operation.automations", "automations", PermissionScopeKind.None);
        yield return Def("automations.showOnScreens", "operation.automations", "automations", PermissionScopeKind.None);
        yield return Def("alarms.raise.script", "operation.automations", "automations", PermissionScopeKind.Devices, [ConstraintKind.PriorityRange]);
        yield return Def("events.emit.script", "operation.automations", "automations", PermissionScopeKind.None);
        yield return Def("notifications.send.script", "operation.automations", "automations", PermissionScopeKind.None);
        yield return Def("devices.virtual.script", "operation.automations", "automations", PermissionScopeKind.Locations);

        yield return Def("operate.workspaces.save", "operation.workspace", "rights", PermissionScopeKind.None);
        yield return Def("operate.workspaces.publish", "operation.workspace", "rights", PermissionScopeKind.None);
        yield return Def("operate.duringMaintenance", "operation.workspace", "maintenance", PermissionScopeKind.None, sensitive: true);

        foreach (var code in new[] { "reports.run", "reports.operators", "reports.schedule", "reports.schedule.manage", "config.reports.view", "config.reports.edit" })
        {
            yield return Def(code, "reports", "reports", PermissionScopeKind.None, sensitive: code == "reports.operators");
        }

        foreach (var code in new[] { "config.registry.view", "config.registry.edit", "config.alarms.view", "config.alarms.edit", "config.automations.view", "config.automations.edit", "config.synoptics.view", "config.synoptics.edit" })
        {
            yield return Def(code, "configuration", "configuration", PermissionScopeKind.Locations);
        }

        foreach (var code in new[]
        {
            "config.integrations.view", "config.integrations.edit", "config.integrations.install", "config.integrations.operate",
            "config.calendars.view", "config.calendars.edit", "config.history.view", "config.history.edit", "config.users.view", "config.users.edit", "config.rights.view", "config.rights.edit",
            "config.publish", "config.approve", "config.locks.break", "config.maintenance", "config.notifications.view", "config.notifications.edit", "config.system.health",
            "config.licence", "config.system.cluster", "config.scripts.view", "config.scripts.edit",
        })
        {
            yield return Def(code, "configuration", "configuration", PermissionScopeKind.None, sensitive: code is "config.rights.edit" or "config.users.edit" or "config.history.edit" or "config.licence" or "config.system.cluster" or "config.scripts.edit");
        }

        foreach (var code in new[] { "admin.audit.view", "admin.sessions.view", "admin.sessions.manage", "admin.workstations.view", "admin.workstations.manage", "admin.health.view", "admin.diagnostics.export", "admin.privacy", "admin.bi.manage" })
        {
            yield return Def(code, "administration", "administration", PermissionScopeKind.None, sensitive: code is "admin.privacy" or "admin.bi.manage");
        }
    }

    /// <summary>The definition of a generated command permission <c>commands.&lt;capability&gt;.&lt;command&gt;</c>.</summary>
    /// <param name="code">The code.</param>
    /// <returns>The definition.</returns>
    public static PermissionDefinition Command(PermissionCode code) => new(code, "operation.commands", "commands",
        "rights.permission." + code.Value + ".label", "rights.permission." + code.Value + ".description", PermissionScopeKind.Devices,
        new HashSet<ConstraintKind> { ConstraintKind.RequireReason, ConstraintKind.RequireFourEyes, ConstraintKind.RequireStepUp, ConstraintKind.ClientKinds }, false);

    private static PermissionDefinition Def(string code, string family, string module, PermissionScopeKind kind, ConstraintKind[]? constraints = null, bool sensitive = false) =>
        new(PermissionCode.FromTrusted(code), family, module, "rights.permission." + code + ".label", "rights.permission." + code + ".description", kind,
            constraints is { } c ? new HashSet<ConstraintKind>(c) : NoConstraints, sensitive);
}
