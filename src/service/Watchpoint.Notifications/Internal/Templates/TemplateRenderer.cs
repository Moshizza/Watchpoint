using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using NodaTime;
using NodaTime.Text;
using Watchpoint.Notifications.Contracts.Templates;

namespace Watchpoint.Notifications.Internal.Templates;

/// <summary>
/// The placeholder engine of spec NOT §6.2: variables with filters, sections over objects, arrays and truthy values, inverted sections.
/// HTML bodies escape values, JSON bodies JSON-escape them (inside the template's own quotes), text bodies keep them. No code execution.
/// </summary>
/// <param name="validator">The validator (unknown placeholders).</param>
/// <param name="metrics">The metrics (missing values counter).</param>
internal sealed class TemplateRenderer(TemplateValidator validator, NotificationsMetrics? metrics = null) : ITemplateRenderer
{
    private static readonly JavaScriptEncoder _json = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    /// <inheritdoc />
    public RenderedTemplate Render(NotificationTemplate definition, JsonElement model, RenderTarget target)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var template = definition;
        ArgumentNullException.ThrowIfNull(target);
        var missing = new List<string>();
        var subject = template.Subject is null ? null : RenderText(template.Subject, TemplateFormat.Text, model, target, missing);
        var body = RenderText(template.Body, template.Format, model, target, missing);
        if (missing.Count > 0)
        {
            metrics?.MissingValues(missing.Count);
        }

        return new RenderedTemplate(subject, body, missing);
    }

    /// <inheritdoc />
    public IReadOnlyList<TemplateProblem> Validate(NotificationTemplate definition) => validator.Validate(definition);

    /// <summary>Renders one template text.</summary>
    /// <param name="text">The template text.</param>
    /// <param name="format">The escaping.</param>
    /// <param name="model">The data.</param>
    /// <param name="target">Culture and time zone.</param>
    /// <param name="missing">Collects the placeholders without value.</param>
    /// <returns>The rendered text.</returns>
    public static string RenderText(string text, TemplateFormat format, JsonElement model, RenderTarget target, List<string> missing)
    {
        var parsed = TemplateParser.Parse(text);
        var output = new StringBuilder(text.Length + 64);
        var culture = Culture(target.Culture);
        var zone = Zone(target.TimeZone);
        Render(parsed.Nodes, [model], output, format, culture, zone, missing);
        return output.ToString();
    }

    private static void Render(IReadOnlyList<TemplateNode> nodes, List<JsonElement> scopes, StringBuilder output, TemplateFormat format, CultureInfo culture,
        DateTimeZone zone, List<string> missing)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case TextNode t:
                    output.Append(t.Text);
                    break;
                case VariableNode v:
                    var value = Resolve(scopes, v.Path);
                    if (value is not { } found || found.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    {
                        missing.Add(v.Path);
                        break;
                    }

                    var formatted = v.Filters.Aggregate(Scalar(found), (s, f) => Apply(f, s, culture, zone));
                    output.Append(Escape(formatted, format));
                    break;
                case SectionNode s:
                    var section = Resolve(scopes, s.Path);
                    var truthy = section is { } sv && Truthy(sv);
                    if (s.Inverted)
                    {
                        if (!truthy)
                        {
                            Render(s.Children, scopes, output, format, culture, zone, missing);
                        }

                        break;
                    }

                    if (!truthy)
                    {
                        break;
                    }

                    var element = section!.Value;
                    if (element.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in element.EnumerateArray())
                        {
                            scopes.Add(item);
                            Render(s.Children, scopes, output, format, culture, zone, missing);
                            scopes.RemoveAt(scopes.Count - 1);
                        }
                    }
                    else
                    {
                        scopes.Add(element);
                        Render(s.Children, scopes, output, format, culture, zone, missing);
                        scopes.RemoveAt(scopes.Count - 1);
                    }

                    break;
            }
        }
    }

    /// <summary>Resolves a dotted path from the innermost scope outwards.</summary>
    private static JsonElement? Resolve(List<JsonElement> scopes, string path)
    {
        if (path == ".")
        {
            return scopes[^1];
        }

        var segments = path.Split('.');
        for (var i = scopes.Count - 1; i >= 0; i--)
        {
            var current = scopes[i];
            var found = true;
            foreach (var segment in segments)
            {
                if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var next))
                {
                    current = next;
                }
                else
                {
                    found = false;
                    break;
                }
            }

            if (found)
            {
                return current;
            }
        }

        return null;
    }

    private static bool Truthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.Object => true,
        JsonValueKind.String => value.GetString()!.Length > 0,
        JsonValueKind.Number => value.GetDouble() != 0,
        JsonValueKind.True => true,
        _ => false,
    };

    private static string Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => value.GetRawText(),
    };

    private static string Apply(TemplateFilter filter, string value, CultureInfo culture, DateTimeZone zone) => filter.Name switch
    {
        "upper" => value.ToUpper(culture),
        "lower" => value.ToLower(culture),
        "truncate" => int.TryParse(filter.Argument, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && value.Length > n
            ? value[..Math.Max(0, n - 1)].TrimEnd() + "…"
            : value,
        "time" => Instant(value) is { } t ? Spaces(t.InZone(zone).ToDateTimeUnspecified().ToString("g", culture)) : value,
        "date" => Instant(value) is { } d ? Spaces(d.InZone(zone).ToDateTimeUnspecified().ToString("d", culture)) : value,
        "duration" => Duration(value),
        _ => value,
    };

    /// <summary>ICU puts (narrow) no-break spaces in dates and times: plain spaces keep SMS in GSM-7 and texts readable everywhere.</summary>
    private static string Spaces(string value) => value.Replace('\u202F', ' ').Replace('\u00A0', ' ');

    private static Instant? Instant(string value)
    {
        var parsed = InstantPattern.ExtendedIso.Parse(value);
        if (parsed.Success)
        {
            return parsed.Value;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto) ? NodaTime.Instant.FromDateTimeOffset(dto) : null;
    }

    /// <summary>Formats seconds or an ISO-8601 duration as <c>1d 2h 3m 4s</c> (zero parts left out).</summary>
    private static string Duration(string value)
    {
        TimeSpan span;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            span = TimeSpan.FromSeconds(seconds);
        }
        else
        {
            try
            {
                span = System.Xml.XmlConvert.ToTimeSpan(value);
            }
            catch (FormatException)
            {
                return value;
            }
        }

        var parts = new List<string>();
        if (span.Days > 0)
        {
            parts.Add(span.Days.ToString(CultureInfo.InvariantCulture) + "d");
        }

        if (span.Hours > 0)
        {
            parts.Add(span.Hours.ToString(CultureInfo.InvariantCulture) + "h");
        }

        if (span.Minutes > 0)
        {
            parts.Add(span.Minutes.ToString(CultureInfo.InvariantCulture) + "m");
        }

        if (span.Seconds > 0 || parts.Count == 0)
        {
            parts.Add(span.Seconds.ToString(CultureInfo.InvariantCulture) + "s");
        }

        return string.Join(' ', parts);
    }

    private static string Escape(string value, TemplateFormat format) => format switch
    {
        TemplateFormat.Html => WebUtility.HtmlEncode(value),
        TemplateFormat.Json => _json.Encode(value),
        _ => value,
    };

    internal static CultureInfo Culture(string? name)
    {
        try
        {
            return string.IsNullOrWhiteSpace(name) ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(name);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }

    internal static DateTimeZone Zone(string? id) => (id is null ? null : DateTimeZoneProviders.Tzdb.GetZoneOrNull(id)) ?? DateTimeZone.Utc;
}
