using Watchpoint.Alarms.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Time;
using EventCategory = Watchpoint.History.Contracts.EventCategory;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Federation.Tests;

/// <summary>What happens at a child site.</summary>
internal sealed class ChildSamples
{
    private static readonly TypeRef _type = new(TypeId.FromTrusted("ac.door"), new SemVersion(1, 0, 0));
    private static readonly DeviceId _door = TestIds.Device(1);

    public static Location Place { get; } = new(TestIds.Location(1), null, LocalizedName.Of("Hall"), LocationKind.Building, "hall", 0, null, null, null, 0, 1);

    public ChildData Data { get; } = new();

    public DateTimeOffset Now { get; set; } = TestClock.DefaultStart;

    public static Device Device(int number) => new(TestIds.Device(number), _type, TestIds.Server(1), null, $"{number}", null, $"Door {number}", TestIds.Location(1), [], new Dictionary<string, WpValue>(),
        new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, TestClock.DefaultStart, 1);

    public DeviceState State(int number, OverallState overall = OverallState.Normal) => new(
        TestIds.Device(number).Value, EntityKind.Device, _type, new Dictionary<PropertyPath, PropertyState>(), new HealthState(Connectivity.Online, [], null, Now, Now),
        new StateSummary(overall, overall, null, new Dictionary<PropertyPath, Severity>()), false, new Dictionary<EventPath, LastEvent>(), 1, Now);

    public LogRecord Event(string kind, string? text = null, string field = "text") => Event("event", kind, EventCategory.Device, new EventSource(_door.Value, false, "Door 1", "ac.door", null, [], null, []), text, field);

    public LogRecord SystemEvent(string kind) => Event("sysevent", kind, EventCategory.System, null);

    public LogRecord Raised(int priority, Guid? alarm = null, string change = "raised") => Record("alarm." + change, new AlarmTransitionBody(
        alarm ?? Guid.CreateVersion7(), Guid.NewGuid(), "door.forced", 1, AlarmHistoryState.Active, priority, priority, 1, Now, Now, _door.Value, ClosedAt: change == "closed" ? Now : null));

    /// <summary>A record that is never for another site.</summary>
    public LogRecord Notified() => Record("alarm.notificationStatus", new AlarmNotificationStatusBody(Guid.NewGuid(), "somebody", "mail", "sent"));

    /// <summary>A record whose body is not what its kind says.</summary>
    public LogRecord Broken() => Record("alarm.raised", "nothing");

    /// <summary>An alarm that is open now.</summary>
    public Alarm Open()
    {
        var alarm = new Alarm
        {
            Id = AlarmId.New(), RuleId = AlarmRuleId.New(), RuleVersion = 1, RuleKey = "door.forced", Source = new AlarmSource(_door), Partition = 0, State = AlarmState.Active, Priority = 500, InitialPriority = 500,
            Title = Message.Of("alarms.title", ("name", "Door forced")), RaisedAt = Now, LastOccurrenceAt = Now,
        };
        Data.Open(alarm);
        return alarm;
    }

    private LogRecord Event(string record, string kind, EventCategory category, EventSource? source, string? text = null, string field = "text")
    {
        var written = Record(record, new { });
        Data.Journal[written.Envelope.Id] = new JournalEvent(
            written.Envelope.Id, 1, kind, category, Severity.Normal, null, Now, source, RecordOrigin.System,
            text is null ? new Dictionary<string, WpValue>() : new Dictionary<string, WpValue> { [field] = WpValue.String(text) }, Message.Of("events.some.title"), RecordCorrelation.None, []);
        return written;
    }

    private LogRecord Record<T>(string kind, T body) =>
        new(1, new LogEnvelope(Guid.CreateVersion7(), kind, Now, null, 0, _door, null, RecordOrigin.System, RecordCorrelation.None, Data.SerializeBody(kind, body)));
}
