using Watchpoint.Alarms.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>The expression context of one evaluation: <c>device</c>, <c>event</c>, the calendars and <c>linkedState</c>.</summary>
internal sealed class EvaluationContext(DateTimeOffset now, SiteTimeZone zone, DeviceId? device, IExprObject? deviceObject, IExprObject? eventObject,
    ICalendarProbe calendars, IAlarmDeviceSource devices) : IEvaluationContext
{
    public DateTimeOffset Now => now;

    public SiteTimeZone SiteTimeZone => zone;

    public bool TryGetVariable(string name, out IExprObject value)
    {
        var found = name switch
        {
            "device" => deviceObject,
            "event" => eventObject,
            _ => null,
        };
        value = found!;
        return found is not null;
    }

    public bool InSchedule(string calendarKey, DateTimeOffset at) => calendars.IsActive(calendarKey, at);

    public bool TryCallFunction(string name, IReadOnlyList<WpValue> arguments, out WpValue result)
    {
        if (name == AlarmFunctions.LinkedState && device is { } source && arguments is [{ Kind: WpValueKind.String } kind, { Kind: WpValueKind.String } path])
        {
            result = WpValue.List(devices.LinkedState(source, kind.AsString(), path.AsString()));
            return true;
        }

        result = WpValue.Null;
        return false;
    }
}
