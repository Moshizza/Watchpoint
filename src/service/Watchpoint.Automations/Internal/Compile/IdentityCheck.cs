using System.Text.Json;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Commands.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Automations.Internal.Compile;

/// <summary>What the rights say about an automation.</summary>
/// <param name="Problems">The problems.</param>
/// <param name="StepUp">Whether publishing it needs a fresh proof of who publishes.</param>
internal sealed record IdentityVerdict(IReadOnlyList<Problem> Problems, bool StepUp);

/// <summary>
/// Checks who an automation acts as and what that identity may do (spec AUT §5): an existing Script user, with a right for every command on
/// every device it can go to, whom the publisher may let act. Every command is checked again when it is sent.
/// </summary>
/// <param name="site">The devices and types.</param>
/// <param name="users">The users.</param>
/// <param name="rights">The rights.</param>
/// <param name="delegation">Who may let whom act.</param>
/// <param name="time">The clock.</param>
internal sealed class IdentityCheck(SiteTypes site, IUserDirectory users, IRightsEvaluator rights, IRightsDelegation delegation, TimeProvider time)
{
    /// <summary>The permission to send commands before all others.</summary>
    public static readonly PermissionCode Critical = PermissionCode.FromTrusted("commands.priority.critical");

    /// <summary>The permission to start automations.</summary>
    public static readonly PermissionCode Run = PermissionCode.FromTrusted(AutomationPermissions.Run);

    private static readonly PermissionCode _view = PermissionCode.FromTrusted("operate.devices.view");
    private static readonly PermissionCode _viewAutomations = PermissionCode.FromTrusted(AutomationPermissions.View);
    private static readonly PermissionCode _personalData = PermissionCode.FromTrusted(Watchpoint.Model.Contracts.PersonalData.Permission);
    private static readonly PermissionCode _viewAlarms = PermissionCode.FromTrusted("alarms.view");
    private static readonly PermissionCode _viewSystemEvents = PermissionCode.FromTrusted(Watchpoint.Events.Contracts.EventPermissions.SystemEventsView);
    private static readonly PermissionCode _acknowledge = PermissionCode.FromTrusted("alarms.acknowledge");
    private static readonly PermissionCode _comment = PermissionCode.FromTrusted("alarms.comment");
    private static readonly PermissionCode _close = PermissionCode.FromTrusted("alarms.close");

    /// <summary>Checks an automation.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="publisher">Who publishes it; <see langword="null"/>: unknown, which is refused.</param>
    /// <returns>The verdict.</returns>
    public IdentityVerdict Check(Automation automation, UserId? publisher)
    {
        ArgumentNullException.ThrowIfNull(automation);
        List<Problem> problems = [];
        var now = time.GetUtcNow();
        // Life safety is as serious as a critical command: its commands go before all others.
        var stepUp = automation.Safety;
        if (Unusable(automation.Identity, now) is { } unusable)
        {
            problems.Add(Fields.Error(AutomationErrors.IdentityUnusable, "/identity", ("reason", unusable)));
        }
        else
        {
            var name = users.Get(automation.Identity).Value.DisplayName;
            var refusal = publisher is { } who ? delegation.Check(who, automation.Identity) : new DelegationRefusal(null, "actor_unknown");
            if (refusal is not null)
            {
                problems.Add(Fields.Error(AutomationErrors.IdentityDelegation, "/identity", ("identity", name), ("permission", refusal.Permission?.Value), ("reason", refusal.Reason)));
            }

            // The identity keeps the right when whoever published leaves; the publisher has it too, because they hold every right of the identity.
            if (automation.Safety && !rights.HasPermission(automation.Identity, Critical, now))
            {
                problems.Add(Fields.Error(AutomationErrors.SafetyNotAllowed, "/safety", ("identity", name), ("permission", Critical.Value)));
            }

            CheckTrigger(automation, name, now, problems);
            foreach (var step in automation.Steps.OfType<Step.Command>())
            {
                stepUp |= CheckStep(automation, step, name, now, problems);
            }

            foreach (var step in automation.Steps.OfType<Step.Effect>())
            {
                CheckEffect(automation, step, name, now, problems);
            }

            foreach (var step in automation.Steps.OfType<Step.OnCameras>())
            {
                CheckCameras(automation, step, name, now, problems);
            }
        }

        // An automation that is off does nothing: switching one off must never fail for want of a right.
        return automation.Enabled
            ? new IdentityVerdict(problems, stepUp)
            : new IdentityVerdict([.. problems.Select(x => x with { Severity = ProblemSeverity.Warning })], false);
    }

    /// <summary>Why a user cannot be the identity of an automation.</summary>
    /// <param name="id">The user.</param>
    /// <param name="now">The time.</param>
    /// <returns>The reason, or <see langword="null"/>.</returns>
    public string? Unusable(UserId id, DateTimeOffset now) => !users.Get(id).TryGetValue(out var user, out _) ? "not_found"
        : user.Kind != UserKind.Script ? "not_script"
        : !user.Enabled || user.ValidFrom > now || user.ValidUntil <= now ? "disabled"
        : null;

    /// <summary>
    /// Whether a document names a script user that Watchpoint made for itself (spec AUT §5). Its rights were given for something else. An automation
    /// that is published with it already goes on.
    /// </summary>
    /// <param name="automation">The automation.</param>
    /// <param name="before">Who the published one acts as, when there is one.</param>
    /// <returns>The problem, or <see langword="null"/>.</returns>
    public Problem? Reserved(Automation automation, UserId? before)
    {
        ArgumentNullException.ThrowIfNull(automation);
        return automation.Identity != before && users.Get(automation.Identity).TryGetValue(out var user, out _) && BuiltInUsers.Contains(user)
            ? Fields.Error(AutomationErrors.IdentityUnusable, "/identity", ("reason", "reserved"))
            : null;
    }

    /// <summary>The users an automation can act as.</summary>
    /// <returns>The script users that people made, by name, with whether they can act now.</returns>
    public IReadOnlyList<(UserId Id, string Name, bool Usable)> ScriptUsers()
    {
        var now = time.GetUtcNow();
        List<(UserId, string, bool)> found = [];
        string? cursor = null;
        do
        {
            var page = users.Query(new UserQuery(Kind: UserKind.Script), new PageRequest(PageRequest.MaxLimit, cursor));
            found.AddRange(page.Items.Where(u => !BuiltInUsers.Contains(u)).Select(u => (u.Id, u.DisplayName, Unusable(u.Id, now) is null)));
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        return [.. found.OrderBy(u => u.Item2, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Why a start does not run for its identity (spec AUT §5.1): it is no longer usable, or may no longer see what starts the automation.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="device">The device of the trigger, if it has one.</param>
    /// <param name="priority">The priority of the alarm that starts it.</param>
    /// <returns>The code, or <see langword="null"/>.</returns>
    public string? RefusalToStart(Automation automation, DeviceId? device, int? priority = null)
    {
        ArgumentNullException.ThrowIfNull(automation);
        var now = time.GetUtcNow();
        return Unusable(automation.Identity, now) is not null ? AutomationErrors.IdentityUnusable
            : device is { } id && ViewPermissions(automation.Trigger).Any(p => !Allows(rights.Authorize(automation.Identity, p, new AuthorizationTarget.Device(id), now), p, priority))
                || (automation.Trigger is Trigger.ScriptEvent && ViewPermissions(automation.Trigger).Any(p => !rights.HasPermission(automation.Identity, p, now)))
                ? AutomationErrors.IdentityMissingRights
                : null;
    }

    /// <summary>Whether an identity gets the personal fields of the events of scripts: they have no device, so it needs the right for the whole site.</summary>
    /// <param name="identity">The identity.</param>
    /// <returns>Whether it does.</returns>
    public bool MaySeePersonalData(UserId identity) => rights.Authorize(identity, _personalData, new AuthorizationTarget.System(), time.GetUtcNow()).Allowed;

    /// <summary>Whether a user sees an automation, or may start it.</summary>
    /// <param name="user">The user.</param>
    /// <param name="automation">The automation.</param>
    /// <returns>Whether they do.</returns>
    public bool Knows(UserId user, Automation automation)
    {
        ArgumentNullException.ThrowIfNull(automation);
        return MayStart(user, automation)
            || rights.Authorize(user, _viewAutomations, automation.Location is { } place ? new AuthorizationTarget.WholeLocation(place) : new AuthorizationTarget.System(), time.GetUtcNow()).Allowed;
    }

    /// <summary>Whether an identity gets the personal fields of the events of a device (spec AUT §6).</summary>
    /// <param name="identity">The identity.</param>
    /// <param name="device">The device.</param>
    /// <returns>Whether it does.</returns>
    public bool MaySeePersonalData(UserId identity, DeviceId device) => rights.Authorize(identity, _personalData, new AuthorizationTarget.Device(device), time.GetUtcNow()).Allowed;

    /// <summary>Whether an identity may start another automation (spec AUT §5.2): for its whole place, as whoever starts it by hand.</summary>
    /// <param name="identity">The identity.</param>
    /// <param name="called">The other automation.</param>
    /// <returns>Whether it may.</returns>
    public bool MayStart(UserId identity, Automation called)
    {
        ArgumentNullException.ThrowIfNull(called);
        return rights.Authorize(identity, Run, called.Location is { } place ? new AuthorizationTarget.WholeLocation(place) : new AuthorizationTarget.System(), time.GetUtcNow()).Allowed;
    }

    /// <summary>The problems of an identity that may not start what its automation starts.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="find">Finds the others.</param>
    /// <returns>The problems.</returns>
    public IEnumerable<Problem> CheckCalls(Automation automation, Func<AutomationId, Automation?> find)
    {
        ArgumentNullException.ThrowIfNull(automation);
        ArgumentNullException.ThrowIfNull(find);
        if (!users.Get(automation.Identity).TryGetValue(out var identity, out _))
        {
            return [];
        }

        // As the other rights: one that is off does nothing.
        return automation.Steps.OfType<Step.StartAutomation>().Where(s => find(s.Automation) is { } called && !MayStart(automation.Identity, called))
            .Select(s => Fields.Error(AutomationErrors.IdentityMissingRights, s.Path, ("identity", identity.DisplayName), ("permission", Run.Value), ("count", 0), ("devices", Array.Empty<string>()))
                with
            { Severity = automation.Enabled ? ProblemSeverity.Error : ProblemSeverity.Warning });
    }

    /// <summary>Whether the commands of an automation go before all others: it protects life, and its identity still has the right (spec AUT §5.1).</summary>
    /// <param name="automation">The automation.</param>
    /// <returns>Whether they do.</returns>
    public bool GoesFirst(Automation automation)
    {
        ArgumentNullException.ThrowIfNull(automation);
        return automation.Safety && rights.HasPermission(automation.Identity, Critical, time.GetUtcNow());
    }

    /// <summary>The highest risk a step can have: a placeholder in an argument counts as its most dangerous value.</summary>
    /// <param name="definition">The command.</param>
    /// <param name="arguments">The arguments as written.</param>
    /// <returns>The risk.</returns>
    internal static Risk HighestRisk(CommandDefinition definition, JsonElement arguments)
    {
        var risk = definition.Risk;
        foreach (var (name, byValue) in definition.RiskByArgument)
        {
            var given = arguments.TryGetProperty(name, out var value) ? value
                : definition.Parameters.RawElement.TryGetProperty("properties", out var properties) && properties.TryGetProperty(name, out var field)
                    && field.TryGetProperty("default", out var fallback) ? fallback : (JsonElement?)null;
            if (given is not { } known)
            {
                continue;
            }

            // A number can be written in several ways, so it counts as its most dangerous value too.
            var open = known.ValueKind == JsonValueKind.Number || (known.ValueKind == JsonValueKind.String && TextTemplate.Parse(known.GetString()!) is not { IsPlain: true });
            foreach (var (text, higher) in byValue)
            {
                if (higher > risk && (open || string.Equals(text, known.ToString(), StringComparison.OrdinalIgnoreCase)))
                {
                    risk = higher;
                }
            }
        }

        return risk;
    }

    /// <summary>What a run may see of its trigger (spec AUT §5.1): a flow can pass it on, so the identity needs the right to see it itself.</summary>
    /// <param name="trigger">The trigger.</param>
    /// <returns>The permissions, on the device of the trigger when it has one.</returns>
    public static IReadOnlyList<PermissionCode> ViewPermissions(Trigger trigger) => trigger switch
    {
        Trigger.ScriptEvent => [_viewSystemEvents],
        { HasDevice: false } => [],
        Trigger.Alarm => [_view, _viewAlarms],
        _ => [_view],
    };

    /// <summary>A right on alarms counts for their priority too (ALM §13).</summary>
    private static bool Allows(AuthorizationDecision decision, PermissionCode permission, int? priority) =>
        priority is { } known && permission == _viewAlarms ? decision.Allows(known) : decision.Allowed;

    private void CheckTrigger(Automation automation, string identity, DateTimeOffset now, List<Problem> problems)
    {
        // Every alarm that can start it must be one the identity sees: from the most urgent to the least urgent priority of the trigger.
        var (first, last) = automation.Trigger is Trigger.Alarm alarm ? (alarm.MinPriority, alarm.MaxPriority) : ((int?)null, (int?)null);
        foreach (var permission in ViewPermissions(automation.Trigger))
        {
            var hidden = FlowCompiler.ScopeOf(automation.Trigger) is not { } scope ? []
                : site.Devices(scope.Widest()).Where(d => rights.Authorize(automation.Identity, permission, new AuthorizationTarget.Device(d.Id), now) is var decision
                    && !(Allows(decision, permission, first) && Allows(decision, permission, last))).ToList();
            if (OnlyPriorities(automation, permission, hidden, "/trigger", identity, now) is { } limited)
            {
                problems.Add(limited);
            }
            else if (hidden.Count > 0 || !rights.HasPermission(automation.Identity, permission, now))
            {
                problems.Add(Fields.Error(AutomationErrors.IdentityMissingRights, "/trigger", ("identity", identity), ("permission", permission.Value), ("count", hidden.Count),
                    ("devices", Some(hidden))));
            }
        }
    }

    /// <summary>
    /// The problem when the identity sees alarms of every one of these devices, but not of every priority: it names those it sees on all of them, so that the person
    /// knows what to change. <see langword="null"/> when a right is missing, or no priority is seen on all.
    /// </summary>
    private Problem? OnlyPriorities(Automation automation, PermissionCode permission, List<Device> devices, string path, string identity, DateTimeOffset now)
    {
        if (permission != _viewAlarms || devices.Count == 0)
        {
            return null;
        }

        var (min, max) = (1, 1000);
        foreach (var device in devices)
        {
            var decision = rights.Authorize(automation.Identity, permission, new AuthorizationTarget.Device(device.Id), now);
            if (!decision.Allowed || decision.EffectiveConstraints.Priorities is not { } range)
            {
                return null;
            }

            (min, max) = (Math.Max(min, range.Min), Math.Min(max, range.Max));
        }

        return min > max ? null : Fields.Error(AutomationErrors.IdentityPriorities, path, ("identity", identity), ("min", min), ("max", max), ("count", devices.Count), ("devices", Some(devices)));
    }

    private bool CheckStep(Automation automation, Step.Command step, string identity, DateTimeOffset now, List<Problem> problems)
    {
        var permission = PermissionCode.FromTrusted("commands." + step.CommandPath.Value);
        var (devices, certain) = Targets(automation, step);
        var stepUp = false;
        List<Device> without = [], missing = [], unseen = [], sometimes = [], approval = [];
        foreach (var device in devices)
        {
            if (site.Of(device)?.Commands.GetValueOrDefault(step.CommandPath) is not { } definition)
            {
                without.Add(device);
                continue;
            }

            stepUp |= HighestRisk(definition, step.Arguments) == Risk.Critical;
            var target = new AuthorizationTarget.Device(device.Id);
            var decision = rights.Authorize(automation.Identity, permission, target, now);
            if (!decision.Allowed)
            {
                (decision.DenialCode == RightsErrors.OutsideScheduleCode ? sometimes : missing).Add(device);
                continue;
            }

            stepUp |= decision.EffectiveConstraints.RequireStepUp;
            if (decision.EffectiveConstraints.RequireFourEyes)
            {
                approval.Add(device);
            }

            // A selector finds only what its issuer may see (CMD §10): the others would be left out without a word.
            if (step.Target is CommandTarget.Several && !rights.Authorize(automation.Identity, _view, target, now).Allowed)
            {
                unseen.Add(device);
            }
        }

        if (devices.Count == 0)
        {
            // Nothing to look at yet: the command itself says how dangerous it is.
            stepUp |= site.All().Select(t => t.Commands.GetValueOrDefault(step.CommandPath)).OfType<CommandDefinition>().Any(d => HighestRisk(d, step.Arguments) == Risk.Critical);
            if (certain)
            {
                problems.Add(Fields.Error(AutomationErrors.TargetEmpty, step.Path + "/target") with { Severity = ProblemSeverity.Warning });
            }

            if (!rights.HasPermission(automation.Identity, permission, now))
            {
                problems.Add(Fields.Error(AutomationErrors.IdentityMissingRights, step.Path, ("identity", identity), ("permission", permission.Value), ("count", 0), ("devices", Array.Empty<string>())));
            }
        }

        // The command service refuses a larger group as a whole: no device would do anything.
        if (step.Target is CommandTarget.Several && devices.Count > CommandTargetSpec.MaxDevices)
        {
            problems.Add(Fields.Error(CommandErrors.GroupTooLargeCode, step.Path + "/target", ("max", CommandTargetSpec.MaxDevices), ("count", devices.Count)) with
            {
                Severity = certain ? ProblemSeverity.Error : ProblemSeverity.Warning,
            });
        }

        // Which devices a placeholder gives is known in a run only: then a right on some of them can be enough.
        var allowed = devices.Count - missing.Count - without.Count;
        Report(missing, permission, AutomationErrors.IdentityMissingRights, warning: !certain && allowed > 0);
        Report(unseen, _view, AutomationErrors.IdentityMissingRights, warning: !certain);
        Report(sometimes, permission, AutomationErrors.IdentityRightsByCalendar, warning: true);
        if (certain && without.Count > 0 && without.Count < devices.Count)
        {
            problems.Add(Fields.Error(AutomationErrors.CommandUnsupported, step.Path + "/target", ("command", step.CommandPath.Value), ("count", without.Count), ("devices", Some(without)))
                with
            { Severity = ProblemSeverity.Warning });
        }

        if (approval.Count > 0)
        {
            problems.Add(Fields.Error(AutomationErrors.ApprovalRequired, step.Path + "/command", ("command", step.CommandPath.Value), ("count", approval.Count),
                ("devices", Some(approval))));
        }

        return stepUp;

        void Report(List<Device> found, PermissionCode right, string code, bool warning)
        {
            if (found.Count > 0)
            {
                problems.Add(Fields.Error(code, step.Path, ("identity", identity), ("permission", right.Value), ("count", found.Count), ("devices", Some(found)))
                    with
                { Severity = warning ? ProblemSeverity.Warning : ProblemSeverity.Error });
            }
        }
    }

    /// <summary>
    /// What a step needs on alarms (ALM §7.3): on the device it names or that started the run, else anywhere. Whether it is enough for the alarm a run
    /// finds is asked again then.
    /// </summary>
    private void CheckEffect(Automation automation, Step.Effect step, string identity, DateTimeOffset now, List<Problem> problems)
    {
        IReadOnlyList<PermissionCode> needed = step switch
        {
            Step.RaiseAlarm => [_viewAlarms],
            Step.ChangeAlarm s => [_viewAlarms, .. s.Closes ? [_acknowledge] : Array.Empty<PermissionCode>(), .. s.Comment is not null ? [_comment] : Array.Empty<PermissionCode>(),
                .. s.Closes ? [_close] : Array.Empty<PermissionCode>()],
            _ => [],
        };
        var scope = FlowCompiler.ScopeOf(automation.Trigger);
        IReadOnlyList<Device>? devices = step switch
        {
            Step.RaiseAlarm { Device: { IsPlain: true } one } => site.Find(DeviceId.From(Guid.Parse(one.Source))) is { } device ? [device] : [],
            Step.RaiseAlarm { Device.Single: "trigger.device" } or Step.ChangeAlarm { Alarm.Single: "trigger.alarm" } when scope is not null => site.Devices(scope.Widest()),
            _ => null,
        };
        // More urgent needs the one, less urgent the other (ALM §7.3): which it will be is known in a run only.
        var either = step is Step.ChangeAlarm { Priority: not null, Closes: false } ? new[] { _acknowledge, _close } : [];
        var none = either.Length > 0 && !either.Any(p => rights.HasPermission(automation.Identity, p, now));
        foreach (var permission in needed.Concat(either))
        {
            // A system alarm belongs to the whole site.
            var everywhere = step is not Step.RaiseAlarm { Device: null } || Holds(permission, new AuthorizationTarget.System());
            var missing = devices?.Where(d => !Holds(permission, new AuthorizationTarget.Device(d.Id))).ToList() ?? [];
            if (!everywhere || missing.Count > 0 || !rights.HasPermission(automation.Identity, permission, now))
            {
                // Which of the devices it will be is known in a run only.
                if (everywhere && OnlyPriorities(automation, permission, missing, step.Path, identity, now) is { } limited)
                {
                    problems.Add(limited with { Severity = missing.Count < devices!.Count ? ProblemSeverity.Warning : ProblemSeverity.Error });
                    continue;
                }

                var some = either.Contains(permission) ? !none : missing.Count > 0 && missing.Count < devices!.Count;
                problems.Add(Fields.Error(AutomationErrors.IdentityMissingRights, step.Path, ("identity", identity), ("permission", permission.Value), ("count", missing.Count), ("devices", Some(missing)))
                    with
                { Severity = some ? ProblemSeverity.Warning : ProblemSeverity.Error });
            }
        }

        // An alarm that is raised has its priority here already.
        bool Holds(PermissionCode permission, AuthorizationTarget target)
        {
            var decision = rights.Authorize(automation.Identity, permission, target, now);
            return step is Step.RaiseAlarm raised ? decision.Allows(raised.Priority) : decision.Allowed;
        }
    }

    /// <summary>What a step with cameras needs: the right on each of them, and the one to show them on the screens of others.</summary>
    private void CheckCameras(Automation automation, Step.OnCameras step, string identity, DateTimeOffset now, List<Problem> problems)
    {
        if (step is Step.ShowOnScreens && !rights.HasPermission(automation.Identity, CameraFinder.Show, now))
        {
            Missing(CameraFinder.Show, []);
        }

        var (cameras, certain) = step.Cameras switch
        {
            CameraChoice.Named named => ([.. named.Ids.Select(site.Find).OfType<Device>()], true),
            CameraChoice.LinkedTo { Device: { IsPlain: true } one } => (site.CamerasOf(DeviceId.From(Guid.Parse(one.Source))), true),
            CameraChoice.LinkedTo { Device.Single: "trigger.device" } when FlowCompiler.ScopeOf(automation.Trigger) is { } scope =>
                ([.. site.Devices(scope.Widest()).SelectMany(d => site.CamerasOf(d.Id)).DistinctBy(d => d.Id)], false),
            _ => ((IReadOnlyList<Device>?)null, false),
        };
        if (cameras is { Count: 0 } && step.Cameras is CameraChoice.LinkedTo)
        {
            problems.Add(Fields.Error(AutomationErrors.StepNoCamera, step.Path + "/camerasOf") with { Severity = ProblemSeverity.Warning });
        }

        var permission = step is Step.Bookmark ? CameraFinder.Playback : CameraFinder.Live;
        var missing = cameras?.Where(c => !rights.Authorize(automation.Identity, permission, new AuthorizationTarget.Device(c.Id), now).Allowed).ToList() ?? [];
        if (missing.Count > 0 || !rights.HasPermission(automation.Identity, permission, now))
        {
            // Which cameras it will be is known in a run only.
            Missing(permission, missing, !certain && missing.Count > 0 && missing.Count < cameras!.Count);
        }

        void Missing(PermissionCode right, List<Device> devices, bool warning = false) =>
            problems.Add(Fields.Error(AutomationErrors.IdentityMissingRights, step.Path, ("identity", identity), ("permission", right.Value), ("count", devices.Count), ("devices", Some(devices)))
                with
            { Severity = warning ? ProblemSeverity.Warning : ProblemSeverity.Error });
    }

    /// <summary>The devices a step can reach now, and whether it will reach all of them.</summary>
    private (IReadOnlyList<Device> Devices, bool Certain) Targets(Automation automation, Step.Command step)
    {
        switch (step.Target)
        {
            case CommandTarget.Device { Id.IsPlain: true } one:
                return (site.Find(DeviceId.From(Guid.Parse(one.Id.Source))) is { } device ? [device] : [], false);
            case CommandTarget.Several several:
                return (site.Devices(several.Selector.Widest()), !several.Selector.HasPlaceholders);
            case CommandTarget.Device { Id.Single: "trigger.device" } when FlowCompiler.ScopeOf(automation.Trigger) is { } scope:
                return (site.Devices(scope.Widest()), false);
            default:
                return (site.Devices(new DeviceQuery(Enabled: true)), false);
        }
    }

    /// <summary>The first devices of a list: enough to see which ones are meant.</summary>
    private static List<Guid> Some(List<Device> devices) => [.. devices.Take(10).Select(d => d.Id.Value)];
}
