namespace Watchpoint.Notifications.Contracts.Templates;

/// <summary>The format of a template body.</summary>
public enum TemplateFormat
{
    /// <summary>Plain text (SMS, push, text e-mail).</summary>
    Text,

    /// <summary>HTML e-mail: values are HTML-escaped.</summary>
    Html,

    /// <summary>JSON (webhook): values are JSON-escaped.</summary>
    Json,
}

/// <summary>A template per kind × channel × culture (spec NOT §6.1).</summary>
/// <param name="Key">The key; requests name it, defaults use <c>default.&lt;kind&gt;</c>.</param>
/// <param name="Kind">The notification kind.</param>
/// <param name="Channel">The channel.</param>
/// <param name="Culture">The culture: <c>en</c>, <c>fr</c>, <c>ar</c>…</param>
/// <param name="Subject">The subject (e-mail).</param>
/// <param name="Body">The body.</param>
/// <param name="Format">The body format.</param>
/// <param name="Version">The version.</param>
public sealed record NotificationTemplate(string Key, NotificationKind Kind, ChannelKind Channel, string Culture, string? Subject, string Body, TemplateFormat Format, long Version);
