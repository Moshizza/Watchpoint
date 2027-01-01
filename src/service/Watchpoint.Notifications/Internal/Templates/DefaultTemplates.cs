using System.Collections.Frozen;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Templates;

namespace Watchpoint.Notifications.Internal.Templates;

/// <summary>
/// The shipped templates (spec NOT §6.1): for every kind × channel × culture (en, fr, ar), built from the phrase files
/// <c>DefaultTemplates/&lt;culture&gt;.json</c>. E-mail is HTML (<c>dir="rtl"</c> in Arabic) with a subject, SMS and push are text, webhooks
/// are JSON. Sites override them per key, channel and culture (CFG <c>notifications.template</c>).
/// </summary>
internal sealed class DefaultTemplates
{
    /// <summary>The prefix of default template keys: <c>default.&lt;kind&gt;</c>.</summary>
    public const string KeyPrefix = "default.";

    private const string Prefix = "Watchpoint.Notifications.DefaultTemplates.";
    private static readonly JavaScriptEncoder _json = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    private readonly FrozenDictionary<string, Phrases> _phrases;
    private readonly FrozenDictionary<(string Key, ChannelKind Channel, string Culture), NotificationTemplate> _templates;

    public DefaultTemplates()
    {
        var assembly = typeof(DefaultTemplates).Assembly;
        var phrases = new Dictionary<string, Phrases>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            var culture = name[Prefix.Length..^".json".Length];
            phrases[culture] = JsonSerializer.Deserialize(stream, NotificationsJson.Default.Phrases)!;
        }

        _phrases = phrases.ToFrozenDictionary(StringComparer.Ordinal);
        var templates = new Dictionary<(string, ChannelKind, string), NotificationTemplate>();
        foreach (var (culture, p) in _phrases)
        {
            foreach (var (kind, k) in p.Kinds)
            {
                var key = KeyPrefix + kind;
                var notificationKind = new NotificationKind(kind);
                templates[(key, ChannelKind.Email, culture)] = new(key, notificationKind, ChannelKind.Email, culture, k.Subject, Html(culture, p, k, notificationKind), TemplateFormat.Html, 0);
                templates[(key, ChannelKind.Sms, culture)] = new(key, notificationKind, ChannelKind.Sms, culture, null, k.Sms, TemplateFormat.Text, 0);
                templates[(key, ChannelKind.Push, culture)] = new(key, notificationKind, ChannelKind.Push, culture, k.Subject, k.Sms, TemplateFormat.Text, 0);
                templates[(key, ChannelKind.Webhook, culture)] = new(key, notificationKind, ChannelKind.Webhook, culture, null, Json(kind, k), TemplateFormat.Json, 0);
            }
        }

        _templates = templates.ToFrozenDictionary();
    }

    /// <summary>Gets the cultures shipped.</summary>
    public IReadOnlyCollection<string> Cultures => _phrases.Keys;

    /// <summary>Gets every shipped template.</summary>
    public IEnumerable<NotificationTemplate> All => _templates.Values;

    /// <summary>Finds a shipped template.</summary>
    /// <param name="key">The key.</param>
    /// <param name="channel">The channel.</param>
    /// <param name="culture">The culture (exact).</param>
    /// <returns>The template, or <see langword="null"/>.</returns>
    public NotificationTemplate? Find(string key, ChannelKind channel, string culture) => _templates.GetValueOrDefault((key, channel, culture));

    /// <summary>The localized label of a priority band, e.g. <c>critical</c> → <c>Critique</c>.</summary>
    /// <param name="band">The band.</param>
    /// <param name="culture">The culture.</param>
    /// <returns>The label, or the band itself.</returns>
    public string PriorityLabel(string band, string culture) =>
        (_phrases.GetValueOrDefault(culture) ?? _phrases.GetValueOrDefault(Language(culture)) ?? _phrases["en"]).Priority.GetValueOrDefault(band) ?? band;

    /// <summary>What stands for a name that is unknown, or that the reader may not see.</summary>
    /// <param name="culture">The culture.</param>
    /// <returns>The texts.</returns>
    public NeutralPhrases Neutral(string culture) =>
        (_phrases.GetValueOrDefault(culture) ?? _phrases.GetValueOrDefault(Language(culture)) ?? _phrases["en"]).Neutral;

    /// <summary>The body of a short SMS (spec NOT §9.1): no title, device, place or name.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="culture">The culture.</param>
    /// <returns>The template.</returns>
    public string Short(NotificationKind kind, string culture)
    {
        var s = (_phrases.GetValueOrDefault(culture) ?? _phrases.GetValueOrDefault(Language(culture)) ?? _phrases["en"]).Short;
        if (kind.ForOutsiders && s.Kinds.TryGetValue(kind.Value, out var all))
        {
            return all;
        }

        return (s.Kinds.GetValueOrDefault(kind.Value) ?? s.Other) + " " + s.Open + "{{#link.web}}: {{link.web}}{{/link.web}}";
    }

    /// <summary>The Teams or Slack preset body of a webhook (spec NOT §8.2), in the culture.</summary>
    /// <param name="preset"><c>teams</c> or <c>slack</c>.</param>
    /// <param name="kind">The kind.</param>
    /// <param name="culture">The culture.</param>
    /// <returns>The JSON template, or <see langword="null"/> for <c>generic</c>.</returns>
    public string? Preset(string? preset, NotificationKind kind, string culture)
    {
        var p = _phrases.GetValueOrDefault(culture) ?? _phrases.GetValueOrDefault(Language(culture)) ?? _phrases["en"];
        if (!p.Kinds.TryGetValue(kind.Value, out var k) && !p.Kinds.TryGetValue(NotificationKind.Custom.Value, out k))
        {
            return null;
        }

        var title = _json.Encode(k.Subject);
        var text = _json.Encode(string.Join("\n\n", k.Lines));
        var open = _json.Encode(p.OpenLink);
        return preset switch
        {
            "teams" => "{\"type\":\"message\",\"attachments\":[{\"contentType\":\"application/vnd.microsoft.card.adaptive\",\"content\":{"
                + "\"$schema\":\"http://adaptivecards.io/schemas/adaptive-card.json\",\"type\":\"AdaptiveCard\",\"version\":\"1.4\",\"body\":["
                + "{\"type\":\"TextBlock\",\"size\":\"Medium\",\"weight\":\"Bolder\",\"wrap\":true,\"text\":\"" + title + "\"},"
                + "{\"type\":\"TextBlock\",\"wrap\":true,\"text\":\"" + text + "\"}]"
                + (kind.ForOutsiders ? string.Empty : ",\"actions\":[{\"type\":\"Action.OpenUrl\",\"title\":\"" + open + "\",\"url\":\"{{link.web}}\"}]") + "}}]}",
            "slack" => "{\"text\":\"" + title + "\",\"blocks\":["
                + "{\"type\":\"header\",\"text\":{\"type\":\"plain_text\",\"text\":\"" + title + "\"}},"
                + "{\"type\":\"section\",\"text\":{\"type\":\"mrkdwn\",\"text\":\"" + text + "\"}}"
                + (kind.ForOutsiders ? string.Empty : ",{\"type\":\"actions\",\"elements\":[{\"type\":\"button\",\"text\":{\"type\":\"plain_text\",\"text\":\"" + open + "\"},\"url\":\"{{link.web}}\"}]}") + "]}",
            _ => null,
        };
    }

    internal static string Language(string culture) => culture.Split('-')[0];

    private static string Html(string culture, Phrases p, KindPhrases k, NotificationKind kind)
    {
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html>\n<html lang=\"").Append(culture).Append("\" dir=\"").Append(p.Dir).Append("\">\n<head><meta charset=\"utf-8\"><title>")
            .Append(k.Subject).Append("</title></head>\n<body dir=\"").Append(p.Dir).Append("\" style=\"font-family:Segoe UI,Arial,sans-serif;\">\n")
            .Append("<p><img src=\"cid:logo\" alt=\"Watchpoint\" height=\"32\"></p>\n<h2>").Append(k.Subject).Append("</h2>\n");
        foreach (var line in k.Lines)
        {
            html.Append(line.Contains('\n', StringComparison.Ordinal) ? "<p style=\"white-space:pre-line;\">" : "<p>").Append(line).Append("</p>\n");
        }

        if (kind.IsAlarm && kind != NotificationKind.AlarmSummary)
        {
            html.Append("<ol title=\"").Append(WebUtility.HtmlEncode(p.Procedure)).Append("\">{{#alarm.procedure}}<li>{{title}}</li>{{/alarm.procedure}}</ol>\n");
        }

        if (!kind.ForOutsiders)
        {
            html.Append("{{#link.web}}<p><a href=\"{{link.web}}\">").Append(WebUtility.HtmlEncode(p.OpenLink)).Append("</a></p>{{/link.web}}\n");
        }

        html.Append("<hr><p style=\"color:#666;font-size:small;\">").Append(p.Footer).Append("</p>\n</body>\n</html>\n");
        return html.ToString();
    }

    private static string Json(string kind, KindPhrases k)
    {
        var alarm = kind.StartsWith("alarm.", StringComparison.Ordinal) && kind != NotificationKind.AlarmSummary.Value
            ? ",\"alarm\":{\"id\":\"{{alarm.id}}\",\"priority\":\"{{alarm.priority}}\",\"priorityBand\":\"{{alarm.priorityBand}}\",\"source\":\"{{source.name}}\",\"location\":\"{{source.locationPath}}\",\"raisedAt\":\"{{alarm.raisedAt}}\"}"
            : string.Empty;
        return "{\"kind\":\"" + kind + "\",\"site\":\"{{site.name}}\",\"subject\":\"" + _json.Encode(k.Subject) + "\",\"text\":\""
            + _json.Encode(string.Join("\n", k.Lines)) + "\",\"link\":\"" + (new NotificationKind(kind).ForOutsiders ? string.Empty : "{{link.web}}") + "\"" + alarm + "}";
    }
}

/// <summary>The phrases of one culture (<c>DefaultTemplates/&lt;culture&gt;.json</c>).</summary>
internal sealed record Phrases(string Dir, string OpenLink, string Procedure, string Footer, IReadOnlyDictionary<string, string> Priority, NeutralPhrases Neutral, ShortPhrases Short,
    IReadOnlyDictionary<string, KindPhrases> Kinds);

/// <summary>Neutral texts in the place of names.</summary>
internal sealed record NeutralPhrases(string UnknownUser, string UnknownGroup, string OtherLocations, string PartOfTheSite);

/// <summary>The texts of SMS that say as little as possible.</summary>
internal sealed record ShortPhrases(string Open, string Other, IReadOnlyDictionary<string, string> Kinds);

/// <summary>The phrases of one kind.</summary>
internal sealed record KindPhrases(string Subject, IReadOnlyList<string> Lines, string Sms);
