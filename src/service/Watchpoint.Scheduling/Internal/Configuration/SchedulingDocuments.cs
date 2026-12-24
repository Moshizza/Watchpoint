using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using NodaTime;
using NodaTime.Text;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Scheduling.Internal.Configuration;

/// <summary>A document value that cannot be read: where it is and what was expected.</summary>
/// <param name="path">The JSON pointer of the value.</param>
/// <param name="expected">The expected format.</param>
internal sealed class DocumentValueException(string path, string expected) : FormatException($"{path}: expected {expected}.")
{
    /// <summary>Gets the JSON pointer of the value.</summary>
    public string Path { get; } = path;

    /// <summary>Gets the expected format.</summary>
    public string Expected { get; } = expected;
}

/// <summary>
/// The configuration documents of the scheduling module (spec CFG §4: <c>scheduling.calendar</c>, <c>scheduling.holidaySet</c>). They hold
/// the whole object, so that a published version can be restored; the <c>jsonb</c> columns of <c>wp_scheduling</c> use the same parts.
/// </summary>
internal static class SchedulingDocuments
{
    /// <summary>The module name.</summary>
    public const string Module = "Scheduling";

    /// <summary>The calendar type.</summary>
    public const string CalendarType = "scheduling.calendar";

    /// <summary>The holiday set type.</summary>
    public const string HolidaySetType = "scheduling.holidaySet";

    private const string EndOfDay = "24:00";
    private const string DateFormat = "yyyy-MM-dd";

    private static readonly LocalTimePattern _minutes = LocalTimePattern.CreateWithInvariantCulture("HH:mm");
    private static readonly LocalTimePattern _seconds = LocalTimePattern.CreateWithInvariantCulture("HH:mm:ss");

    private static readonly (string Name, IsoDayOfWeek Day)[] _days =
    [
        ("monday", IsoDayOfWeek.Monday), ("tuesday", IsoDayOfWeek.Tuesday), ("wednesday", IsoDayOfWeek.Wednesday), ("thursday", IsoDayOfWeek.Thursday),
        ("friday", IsoDayOfWeek.Friday), ("saturday", IsoDayOfWeek.Saturday), ("sunday", IsoDayOfWeek.Sunday),
    ];

    /// <summary>The content of a calendar's document.</summary>
    /// <param name="calendar">The calendar.</param>
    /// <returns>The document.</returns>
    public static JsonElement Of(Calendar calendar)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        var o = new JsonObject { ["key"] = calendar.Key, ["name"] = NameJson(calendar.Name) };
        if (!string.IsNullOrEmpty(calendar.TimeZone))
        {
            o["timeZone"] = calendar.TimeZone;
        }

        o["weekly"] = WeeklyJson(calendar);
        o["exceptions"] = ExceptionsJson(calendar);
        o["holidaySets"] = HolidaySetsJson(calendar);
        if (calendar.ValidFrom is { } from)
        {
            o["validFrom"] = DateText(from);
        }

        if (calendar.ValidUntil is { } until)
        {
            o["validUntil"] = DateText(until);
        }

        return Element(o);
    }

    /// <summary>The content of a holiday set's document.</summary>
    /// <param name="set">The holiday set.</param>
    /// <returns>The document.</returns>
    public static JsonElement Of(HolidaySet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        var o = new JsonObject { ["name"] = NameJson(set.Name) };
        if (set.CountryCode is { } country)
        {
            o["country"] = country;
        }

        o["days"] = HolidaysJson(set);
        return Element(o);
    }

    /// <summary>The key in a calendar document, whatever else the document holds.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The key, or <see langword="null"/>.</returns>
    public static string? KeyOf(JsonElement? content) =>
        content is { ValueKind: JsonValueKind.Object } document && document.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String ? key.GetString() : null;

    /// <summary>Reads a calendar document.</summary>
    /// <param name="id">The calendar.</param>
    /// <param name="version">The version to give it.</param>
    /// <param name="content">The document.</param>
    /// <returns>The calendar.</returns>
    /// <exception cref="DocumentValueException">A value is not readable.</exception>
    public static Calendar ReadCalendar(Guid id, long version, JsonElement content)
    {
        var zone = OptionalText(content, "timeZone", string.Empty);
        return new Calendar(CalendarId.From(id), Text(content, "key", string.Empty), Name(content, string.Empty), string.IsNullOrEmpty(zone) ? null : zone,
            Property(content, "weekly") is { } weekly ? ReadWeekly(weekly, "/weekly") : new Dictionary<IsoDayOfWeek, IReadOnlyList<TimeRange>>(),
            Property(content, "exceptions") is { } exceptions ? ReadExceptions(exceptions, "/exceptions") : [],
            Property(content, "holidaySets") is { } sets ? ReadHolidaySetUses(sets, "/holidaySets") : [],
            OptionalDate(content, "validFrom"), OptionalDate(content, "validUntil"), version);
    }

    /// <summary>Reads a holiday set document.</summary>
    /// <param name="id">The holiday set.</param>
    /// <param name="version">The version to give it.</param>
    /// <param name="content">The document.</param>
    /// <returns>The holiday set.</returns>
    /// <exception cref="DocumentValueException">A value is not readable.</exception>
    public static HolidaySet ReadHolidaySet(Guid id, long version, JsonElement content) =>
        new(HolidaySetId.From(id), Name(content, string.Empty), OptionalText(content, "country", string.Empty),
            Property(content, "days") is { } days ? ReadHolidays(days, "/days") : [], version);

    /// <summary>The weekly schedule, <c>{ "monday": [{ "start", "end" }], … }</c> (days without ranges are left out).</summary>
    /// <param name="calendar">The calendar.</param>
    /// <returns>The JSON.</returns>
    public static JsonObject WeeklyJson(Calendar calendar)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        var o = new JsonObject();
        foreach (var (name, day) in _days)
        {
            if (calendar.Weekly.TryGetValue(day, out var ranges) && ranges is { Count: > 0 })
            {
                o[name] = RangesJson(ranges);
            }
        }

        return o;
    }

    /// <summary>The exceptions, <c>[{ "date", "mode", "ranges"?, "note"? }]</c>.</summary>
    /// <param name="calendar">The calendar.</param>
    /// <returns>The JSON.</returns>
    public static JsonArray ExceptionsJson(Calendar calendar)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        return
        [
            .. calendar.Exceptions.Select(e =>
            {
                var o = new JsonObject { ["date"] = DateText(e.Date), ["mode"] = ModeText(e.Mode) };
                AddRanges(o, e.Ranges);
                if (e.Note is { } note)
                {
                    o["note"] = note;
                }

                return (JsonNode)o;
            }),
        ];
    }

    /// <summary>The holiday sets a calendar uses, in evaluation order, <c>[{ "set", "mode", "ranges"? }]</c>.</summary>
    /// <param name="calendar">The calendar.</param>
    /// <returns>The JSON.</returns>
    public static JsonArray HolidaySetsJson(Calendar calendar)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        return
        [
            .. calendar.HolidaySets.Select(h =>
            {
                var o = new JsonObject { ["set"] = h.Set.Value.ToString("D"), ["mode"] = ModeText(h.Mode) };
                AddRanges(o, h.Ranges);
                return (JsonNode)o;
            }),
        ];
    }

    /// <summary>The days of a holiday set, <c>[{ "date", "name", "yearly" }]</c>.</summary>
    /// <param name="set">The holiday set.</param>
    /// <returns>The JSON.</returns>
    public static JsonArray HolidaysJson(HolidaySet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        return [.. set.Holidays.Select(h => (JsonNode)new JsonObject { ["date"] = DateText(h.Date), ["name"] = NameJson(h.Name), ["yearly"] = h.RecursYearly })];
    }

    /// <summary>Reads a weekly schedule.</summary>
    /// <param name="value">The JSON.</param>
    /// <param name="path">Its JSON pointer.</param>
    /// <returns>The ranges by day.</returns>
    public static IReadOnlyDictionary<IsoDayOfWeek, IReadOnlyList<TimeRange>> ReadWeekly(JsonElement value, string path)
    {
        Expect(value, JsonValueKind.Object, path);
        var weekly = new Dictionary<IsoDayOfWeek, IReadOnlyList<TimeRange>>();
        foreach (var day in value.EnumerateObject())
        {
            var known = Array.Find(_days, d => d.Name == day.Name);
            if (known.Name is null)
            {
                throw new DocumentValueException($"{path}/{day.Name}", "a day of the week");
            }

            if (ReadRanges(day.Value, $"{path}/{day.Name}") is { Count: > 0 } ranges)
            {
                weekly[known.Day] = ranges;
            }
        }

        return weekly;
    }

    /// <summary>Reads date exceptions.</summary>
    /// <param name="value">The JSON.</param>
    /// <param name="path">Its JSON pointer.</param>
    /// <returns>The exceptions.</returns>
    public static IReadOnlyList<CalendarException> ReadExceptions(JsonElement value, string path) => Items(value, path, (e, at) =>
        new CalendarException(Date(e, "date", at), Mode(e, at), Property(e, "ranges") is { } ranges ? ReadRanges(ranges, at + "/ranges") : null, OptionalText(e, "note", at)));

    /// <summary>Reads the holiday sets a calendar uses.</summary>
    /// <param name="value">The JSON.</param>
    /// <param name="path">Its JSON pointer.</param>
    /// <returns>The uses, in order.</returns>
    public static IReadOnlyList<HolidaySetUse> ReadHolidaySetUses(JsonElement value, string path) => Items(value, path, (e, at) =>
        Guid.TryParseExact(Text(e, "set", at), "D", out var id)
            ? new HolidaySetUse(HolidaySetId.From(id), Mode(e, at), Property(e, "ranges") is { } ranges ? ReadRanges(ranges, at + "/ranges") : null)
            : throw new DocumentValueException(at + "/set", "uuid"));

    /// <summary>Reads the days of a holiday set. A day without a name is named by its date.</summary>
    /// <param name="value">The JSON.</param>
    /// <param name="path">Its JSON pointer.</param>
    /// <returns>The days.</returns>
    public static IReadOnlyList<Holiday> ReadHolidays(JsonElement value, string path) => Items(value, path, (e, at) =>
    {
        var date = Date(e, "date", at);
        return new Holiday(date, Property(e, "name") is null ? LocalizedName.Of(DateText(date)) : Name(e, at),
            Property(e, "yearly") is { } yearly && (yearly.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? yearly.GetBoolean()
                : throw new DocumentValueException(at + "/yearly", "boolean")));
    });

    /// <summary>The text of a range bound pair, for problems.</summary>
    /// <param name="range">The range.</param>
    /// <returns>The start and the end.</returns>
    public static (string Start, string End) RangeText(TimeRange range) =>
        (TimeText(range.Start), range.IsEndMidnightNextDay ? EndOfDay : TimeText(range.End));

    /// <summary>The text of a date.</summary>
    /// <param name="date">The date.</param>
    /// <returns>The ISO 8601 date.</returns>
    public static string DateText(DateOnly date) => date.ToString(DateFormat, CultureInfo.InvariantCulture);

    private static List<TimeRange> ReadRanges(JsonElement value, string path) => Items(value, path, (r, at) =>
    {
        var start = Time(Text(r, "start", at), at + "/start");
        var end = Text(r, "end", at);
        return end is EndOfDay or EndOfDay + ":00" ? TimeRange.UntilMidnight(start) : new TimeRange(start, Time(end, at + "/end"));
    });

    private static JsonArray RangesJson(IReadOnlyList<TimeRange> ranges) => [.. ranges.Select(r =>
    {
        var (start, end) = RangeText(r);
        return (JsonNode)new JsonObject { ["start"] = start, ["end"] = end };
    })];

    private static void AddRanges(JsonObject o, IReadOnlyList<TimeRange>? ranges)
    {
        if (ranges is not null)
        {
            o["ranges"] = RangesJson(ranges);
        }
    }

    private static string TimeText(LocalTime time) => (time.Second == 0 ? _minutes : _seconds).Format(time);

    private static LocalTime Time(string text, string path)
    {
        var parsed = (text.Length == 5 ? _minutes : _seconds).Parse(text);
        return parsed.Success ? parsed.Value : throw new DocumentValueException(path, "HH:mm");
    }

    private static string ModeText(ExceptionMode mode) => mode switch
    {
        ExceptionMode.Open => "open",
        ExceptionMode.Custom => "custom",
        _ => "closed",
    };

    private static ExceptionMode Mode(JsonElement value, string path) => Text(value, "mode", path) switch
    {
        "closed" => ExceptionMode.Closed,
        "open" => ExceptionMode.Open,
        "custom" => ExceptionMode.Custom,
        _ => throw new DocumentValueException(path + "/mode", "closed, open or custom"),
    };

    private static DateOnly? OptionalDate(JsonElement value, string field) => Property(value, field) is null ? null : Date(value, field, string.Empty);

    private static DateOnly Date(JsonElement value, string field, string path) =>
        DateOnly.TryParseExact(Text(value, field, path), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new DocumentValueException($"{path}/{field}", DateFormat);

    private static LocalizedName Name(JsonElement value, string path)
    {
        var at = path + "/name";
        var name = Property(value, "name") ?? throw new DocumentValueException(at, "object");
        Expect(name, JsonValueKind.Object, at);
        var translations = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Property(name, "translations") is { } t)
        {
            Expect(t, JsonValueKind.Object, at + "/translations");
            foreach (var p in t.EnumerateObject())
            {
                translations[p.Name] = Text(t, p.Name, at + "/translations");
            }
        }

        return new LocalizedName(Text(name, "default", at), translations);
    }

    private static JsonObject NameJson(LocalizedName name)
    {
        var o = new JsonObject { ["default"] = name.Default };
        if (name.Translations.Count > 0)
        {
            var translations = new JsonObject();
            foreach (var (culture, text) in name.Translations.OrderBy(t => t.Key, StringComparer.Ordinal))
            {
                translations[culture] = text;
            }

            o["translations"] = translations;
        }

        return o;
    }

    private static List<T> Items<T>(JsonElement value, string path, Func<JsonElement, string, T> read)
    {
        Expect(value, JsonValueKind.Array, path);
        var items = new List<T>();
        foreach (var item in value.EnumerateArray())
        {
            var at = $"{path}/{items.Count.ToString(CultureInfo.InvariantCulture)}";
            Expect(item, JsonValueKind.Object, at);
            items.Add(read(item, at));
        }

        return items;
    }

    private static JsonElement? Property(JsonElement value, string field) => value.TryGetProperty(field, out var found) ? found : null;

    private static string? OptionalText(JsonElement value, string field, string path) => Property(value, field) is null ? null : Text(value, field, path);

    private static string Text(JsonElement value, string field, string path) =>
        Property(value, field) is { ValueKind: JsonValueKind.String } text ? text.GetString()! : throw new DocumentValueException($"{path}/{field}", "string");

    private static void Expect(JsonElement value, JsonValueKind kind, string path)
    {
        if (value.ValueKind != kind)
        {
            throw new DocumentValueException(path, kind == JsonValueKind.Array ? "array" : "object");
        }
    }

    private static JsonElement Element(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
