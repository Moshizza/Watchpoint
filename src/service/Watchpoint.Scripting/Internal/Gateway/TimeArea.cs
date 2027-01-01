using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>The calendars of the site and the clock on its walls (SCR §7 <c>time</c>).</summary>
internal sealed class TimeArea(IScriptCalendars calendars, IRegistryReader registry, TimeProvider time) : IScriptApiArea
{
    public IReadOnlyList<ScriptApiMethod> Methods =>
    [
        new("time.inSchedule", (call, _) => Task.FromResult(InSchedule(call.Arguments[0].GetString()!))),
        new("time.zoned", (call, _) => Task.FromResult(Zoned(call))),
    ];

    private Result<string> InSchedule(string calendar) =>
        calendars.Exists(calendar) ? ScriptJson.Write(calendars.IsActive(calendar, time.GetUtcNow())) : SiteNames.NotFound(calendar);

    private Result<string> Zoned(ScriptCall call)
    {
        var name = call.Argument(0)?.GetString() ?? registry.Site.DefaultTimezone;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(name, out var zone))
        {
            return SiteNames.NotFound(name);
        }

        if (!ScriptJson.Time(call.Argument(1), "/1").TryGetValue(out var at, out var error))
        {
            return error;
        }

        var local = TimeZoneInfo.ConvertTime(at ?? time.GetUtcNow(), zone);
        return ScriptJson.Write(new ScriptZonedTime(
            name, local.Year, local.Month, local.Day, local.Hour, local.Minute, local.Second, local.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)local.DayOfWeek,
            (int)local.Offset.TotalMinutes));
    }
}
