using System.Globalization;
using NodaTime;
using Watchpoint.Kernel.Text;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>
/// Values as text in the language and time zone of a report. The forms are fixed here rather than taken from the operating system, so that a
/// report reads the same on every server: Western digits as in the application, <c>1,234.5</c> in English and Arabic, <c>1 234,5</c> in French.
/// </summary>
internal sealed class ValueFormatter
{
    private readonly NumberFormatInfo _numbers;
    private readonly bool _english;
    private readonly DateTimeZone _zone;
    private readonly ReportTexts.Language _texts;

    public ValueFormatter(string culture, string timeZone, ReportTexts.Language texts)
    {
        Culture = culture;
        TimeZone = timeZone;
        _texts = texts;
        _zone = DateTimeZoneProviders.Tzdb[timeZone];
        _english = culture == "en";
        var numbers = (NumberFormatInfo)CultureInfo.InvariantCulture.NumberFormat.Clone();
        if (culture == "fr")
        {
            (numbers.NumberGroupSeparator, numbers.NumberDecimalSeparator) = ("\u202f", ",");
        }

        _numbers = numbers;
    }

    public string Culture { get; }

    public string TimeZone { get; }

    public DateTimeZone Zone => _zone;

    public bool RightToLeft => SupportedCultures.IsRightToLeft(Culture);

    public ReportTexts.Language Texts => _texts;

    /// <summary>A value as text; empty for none.</summary>
    public string Format(object? value, DataType type) => value switch
    {
        null => string.Empty,
        string text => type == DataType.Term ? _texts.Term(text) : text,
        bool yes => _texts.Of(yes ? "reports.yes" : "reports.no"),
        DateTimeOffset time => type == DataType.Date ? Day(time) : Time(time),
        _ => Number(Convert.ToDouble(value, CultureInfo.InvariantCulture), type),
    };

    public string Number(double value, DataType type) => type switch
    {
        DataType.Duration => Duration(value),
        DataType.Percent => Percent(value * 100).ToString("#,##0.##", _numbers) + (Culture == "fr" ? "\u00a0%" : "%"),
        DataType.WholeNumber => value.ToString("#,##0.#", _numbers),
        _ => value.ToString(Math.Abs(value) >= 100 ? "#,##0.#" : "#,##0.##", _numbers),
    };

    /// <summary>One decimal; two near the whole, which is only written when it is reached: 99.99% is not 100%.</summary>
    private static double Percent(double value) => value is > 99 and < 100 ? Math.Floor(value * 100) / 100 : Math.Round(value, 1, MidpointRounding.AwayFromZero);

    public string Time(DateTimeOffset time) => Local(time).ToString(_english ? "dd MMM yyyy, HH:mm:ss" : "dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>The start of a period: a day, with the hour when it is not midnight (a day of a clock change may start at one).</summary>
    public string Day(DateTimeOffset time)
    {
        var local = Local(time);
        var day = local.ToString(_english ? "dd MMM yyyy" : "dd/MM/yyyy", CultureInfo.InvariantCulture);
        return IsDayStart(time) ? day : day + local.ToString(" HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>A range: whole days are named by their first and last day, others by their times.</summary>
    public string Range(DateTimeOffset from, DateTimeOffset to)
    {
        if (!IsDayStart(from) || !IsDayStart(to))
        {
            return $"{Time(from)} – {Time(to)}";
        }

        return Day(from) == Last(to) ? Last(to) : $"{Day(from)} – {Last(to)}";
    }

    /// <summary>The end of a range: its last day, or the time when it is not the end of a day.</summary>
    public string Last(DateTimeOffset to) => IsDayStart(to) ? Local(to.AddTicks(-1)).ToString(_english ? "dd MMM yyyy" : "dd/MM/yyyy", CultureInfo.InvariantCulture) : Time(to);

    /// <summary>The shortest form that names a period on an axis.</summary>
    public string Axis(DateTimeOffset time)
    {
        var local = Local(time);
        return IsDayStart(time) ? local.ToString(_english ? "dd MMM" : "dd/MM", CultureInfo.InvariantCulture) : local.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    public string Duration(double seconds)
    {
        var total = (long)Math.Round(Math.Abs(seconds), MidpointRounding.AwayFromZero);
        var (days, hours, minutes, rest) = (total / 86_400, total / 3600 % 24, total / 60 % 60, total % 60);
        var text = days > 0 ? Two(days, "d", hours, "h") : hours > 0 ? Two(hours, "h", minutes, "min") : minutes > 0 ? Two(minutes, "min", rest, "s") : Unit(rest, "s");
        return seconds < 0 && total > 0 ? "-" + text : text;

        string Two(long a, string first, long b, string second) => b == 0 ? Unit(a, first) : Unit(a, first) + " " + Unit(b, second);
        string Unit(long n, string unit) => n.ToString("#,##0", _numbers) + "\u00a0" + _texts.Of("reports.units." + unit);
    }

    private bool IsDayStart(DateTimeOffset time)
    {
        var instant = Instant.FromDateTimeOffset(time);
        return instant.InZone(_zone).Date.AtStartOfDayInZone(_zone).ToInstant() == instant;
    }

    private DateTime Local(DateTimeOffset time) => Instant.FromDateTimeOffset(time).InZone(_zone).ToDateTimeUnspecified();
}
