using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Notifications.Tests;

/// <summary>In-memory alarms for the preview and the ALM hook.</summary>
internal sealed class FakeAlarmQuery : IAlarmQuery
{
    private readonly List<Alarm> _alarms = [];

    public void Add(Alarm alarm)
    {
        _alarms.RemoveAll(a => a.Id == alarm.Id);
        _alarms.Add(alarm);
    }

    public static Alarm Alarm(string title, int priority, DateTimeOffset raisedAt, DeviceId? device = null) => new()
    {
        Id = AlarmId.New(),
        RuleId = AlarmRuleId.New(),
        RuleVersion = 1,
        RuleKey = "rule." + title.Replace(' ', '.').ToLowerInvariant(),
        Source = new AlarmSource(device),
        Partition = 3,
        State = AlarmState.Active,
        Priority = priority,
        InitialPriority = priority,
        Title = Message.Of("alarms.title", ("name", title)),
        RaisedAt = raisedAt,
        LastOccurrenceAt = raisedAt,
    };

    public IReadOnlyList<Alarm> GetActive(AlarmFilter filter, IVisibleScope scope) => _alarms;

    public Result<Alarm> Get(AlarmId id) => _alarms.FirstOrDefault(a => a.Id == id) is { } a ? a : Error.NotFound("alarms.alarm.not_found", ("id", id));

    public bool Sees(Alarm alarm, UserId user, IVisibleScope scope) => throw new NotSupportedException();

    public AlarmCounters GetCounters(AlarmFilter filter, IVisibleScope scope) => throw new NotSupportedException();
}
