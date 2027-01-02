using Watchpoint.Alarms.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>What the identity of a link may see at this moment (spec FED §7): the other half of what leaves the site, beside the filter.</summary>
internal sealed class Sight
{
    private static readonly PermissionCode _devices = PermissionCode.FromTrusted("operate.devices.view");
    private static readonly PermissionCode _events = PermissionCode.FromTrusted(EventPermissions.View);
    private static readonly PermissionCode _systemEvents = PermissionCode.FromTrusted(EventPermissions.SystemEventsView);
    private static readonly PermissionCode _personal = PermissionCode.FromTrusted(PersonalData.Permission);

    private readonly IAlarmView _alarms;
    private readonly IVisibleScope _deviceScope;
    private readonly IVisibleScope _eventScope;
    private readonly IVisibleScope _personalScope;
    private readonly bool _seesSystemEvents;

    public Sight(IRightsEvaluator rights, IAlarmVisibility visibility, UserId identity, DateTimeOffset now)
    {
        _alarms = visibility.ViewOf(identity);
        _deviceScope = rights.GetVisibleScope(identity, _devices, now);
        _eventScope = rights.GetVisibleScope(identity, _events, now);
        _personalScope = rights.GetVisibleScope(identity, _personal, now);
        _seesSystemEvents = rights.HasPermission(identity, _systemEvents, now);
    }

    /// <summary>Whether an alarm is seen: its place, its priority and its audience (spec ALM §13).</summary>
    public bool Alarm(Guid alarm, Guid rule, Guid? device, int priority) =>
        _alarms.Sees(AlarmId.From(alarm), AlarmRuleId.From(rule), device is { } id ? DeviceId.From(id) : null, priority);

    public bool Device(DeviceId device) => _deviceScope.ContainsDevice(device);

    public bool Location(LocationId location) => _deviceScope.ContainsLocation(location);

    /// <summary>Whether an event is seen, by the rules of the journal.</summary>
    public bool Event(EventSource? source) => source switch
    {
        null => _seesSystemEvents,
        { IsServer: true } => _eventScope.Everything,
        _ => _eventScope.ContainsDevice(DeviceId.From(source.EntityId)),
    };

    /// <summary>Whether personal data of a device is seen; without a device it needs the right for the whole site.</summary>
    public bool Personal(Guid? device) => _personalScope.Everything || (device is { } id && _personalScope.ContainsDevice(DeviceId.From(id)));

    /// <summary>Whether the same is seen: then nothing has to be sent again.</summary>
    public bool Equals(Sight? other) => other is not null
        && Same(_deviceScope, other._deviceScope)
        && Same(_personalScope, other._personalScope)
        && Same(_eventScope, other._eventScope)
        && _seesSystemEvents == other._seesSystemEvents
        && _alarms.IsSame(other._alarms);

    public override bool Equals(object? obj) => Equals(obj as Sight);

    public override int GetHashCode() => _seesSystemEvents.GetHashCode();

    private static bool Same(IVisibleScope a, IVisibleScope b) =>
        ReferenceEquals(a, b) || (a.Everything == b.Everything && Same(a.Devices, b.Devices) && Same(a.Locations, b.Locations));

    private static bool Same<T>(IReadOnlySet<T>? a, IReadOnlySet<T>? b) => ReferenceEquals(a, b) || (a is not null && b is not null && a.SetEquals(b));
}
