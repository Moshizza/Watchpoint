using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal.Channels.Sms;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Notifications.Internal.Templates;

namespace Watchpoint.Notifications.Internal.Routing;

/// <summary>
/// Renders the message of one recipient on one channel (spec NOT §4 step 5, §6): picks the channel instance and the template (webhook
/// presets and body templates included), completes the model with <c>site</c>, <c>link</c> (deep links to the configured public web URL),
/// <c>recipient</c>, the names the recipient may read (<see cref="RecipientNames"/>) and the localized priority label, and renders it in the recipient's culture and time zone.
/// </summary>
internal sealed class MessageFactory(TemplateCatalog catalog, ITemplateRenderer renderer, IOptions<NotificationsOptions> options, Func<string> siteName, RecipientNames names,
    ILogger<MessageFactory>? logger = null)
{
    public TemplateCatalog Catalog => catalog;

    /// <summary>The channel instance that delivers a channel to an address: the default instance of the kind, or the webhook endpoint named.</summary>
    public static StoredChannel? Instance(Snapshot config, ChannelKind channel, string address)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (channel == ChannelKind.Webhook)
        {
            return config.Channels.TryGetValue(address, out var endpoint) && endpoint.Document.Kind == ChannelKind.Webhook && endpoint.Document.Enabled ? endpoint : null;
        }

        return config.Channels.Values.Where(c => c.Document.Kind == channel && c.Document.Enabled)
            .OrderByDescending(c => c.Document.IsDefault).ThenBy(c => c.Document.InstanceId, StringComparer.Ordinal).FirstOrDefault();
    }

    /// <summary>Renders a message, or returns <see langword="null"/> when no template exists for the kind and channel.</summary>
    public RenderedMessage? Render(NotificationRequest request, ResolvedRecipient recipient, ChannelKind channel, StoredChannel? instance, Snapshot config)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(recipient);
        var culture = recipient.Culture;
        var template = catalog.Find(config, request.TemplateKey, request.Kind, channel, culture);
        if (template is null)
        {
            return null;
        }

        if (channel == ChannelKind.Webhook && instance?.Document.Webhook is { } webhook && request.TemplateKey is null)
        {
            if (webhook.BodyTemplate is { Length: > 0 } body)
            {
                template = template with { Body = body, Format = TemplateFormat.Json };
            }
            else if (catalog.Defaults.Preset(webhook.Preset, request.Kind, template.Culture) is { } preset)
            {
                template = template with { Body = preset, Format = TemplateFormat.Json };
            }
        }

        if (channel is ChannelKind.Sms or ChannelKind.Push)
        {
            if (instance?.Document.Sms?.Short == true && request.Kind != NotificationKind.ContactVerification)
            {
                template = template with { Body = catalog.Defaults.Short(request.Kind, template.Culture), Format = TemplateFormat.Text };
            }
            else if (renderer.Validate(template).Any(p => p.Reason == TemplateValidator.PersonalReason))
            {
                // A template of before the rule, or one that was imported.
                if (logger is not null)
                {
                    NotificationsLog.TemplateNotForSms(logger, template.Key);
                }

                template = catalog.Shipped(request.Kind, channel, culture) ?? template with { Body = catalog.Defaults.Short(request.Kind, template.Culture) };
            }
        }

        var model = Complete(request, recipient, template.Culture);
        var rendered = renderer.Render(template, model, new RenderTarget(culture, recipient.TimeZone));
        var max = options.Value.MaxBodyBytes;
        var text = template.Format == TemplateFormat.Html ? Limit(HtmlText.ToText(rendered.Body), max) : null;
        return new RenderedMessage(rendered.Subject, channel == ChannelKind.Sms ? SmsText.Fit(rendered.Body) : Limit(rendered.Body, max), text, template.Culture);
    }

    /// <summary>The model with <c>site</c>, <c>link</c>, <c>recipient</c> and the localized priority label.</summary>
    public JsonElement Complete(NotificationRequest request, ResolvedRecipient recipient, string culture)
    {
        ArgumentNullException.ThrowIfNull(request);
        var root = request.Model.ValueKind == JsonValueKind.Object ? (JsonObject)JsonNode.Parse(request.Model.GetRawText())! : [];
        root["site"] ??= new JsonObject { ["name"] = siteName() };
        root["recipient"] = new JsonObject { ["name"] = recipient.Label };
        names.Apply(root, recipient, culture);
        if (root["link"] is null && Links(request) is { } links)
        {
            root["link"] = links;
        }

        if (root["alarm"] is JsonObject alarm && alarm["priorityBand"]?.GetValue<string>() is { } band)
        {
            alarm["priorityLabel"] = catalog.Defaults.PriorityLabel(band, culture);
        }

        if (root["summary"] is JsonObject summary)
        {
            // Texts for the reader in the place of the bands.
            if (summary["bands"] is JsonArray bands)
            {
                summary["priorities"] = string.Join(DefaultTemplates.Language(culture) == "ar" ? "، " : ", ",
                    bands.Select(b => b!["count"]!.GetValue<int>().ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + catalog.Defaults.PriorityLabel(b["band"]!.GetValue<string>(), culture)));
                summary.Remove("bands");
            }

            foreach (var one in (summary["alarms"] as JsonArray ?? []).OfType<JsonObject>())
            {
                one["priorityLabel"] = catalog.Defaults.PriorityLabel(one["priorityBand"]?.GetValue<string>() ?? string.Empty, culture);
            }
        }

        using var document = JsonDocument.Parse(root.ToJsonString());
        return document.RootElement.Clone();
    }

    /// <summary>The deep links (spec NOT §6.2): the web client's alarm page and the app link, from the configured public web URL.</summary>
    public JsonObject? Links(NotificationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Kind.ForOutsiders)
        {
            return null;
        }

        var web = options.Value.PublicWebUrl?.TrimEnd('/');
        var scheme = options.Value.MobileLinkScheme;
        var alarm = request.Context.AlarmId;
        if (web is null && alarm is null)
        {
            return null;
        }

        var links = new JsonObject();
        if (web is not null)
        {
            links["web"] = web + (request.Context.Page ?? (alarm is { } a ? "/alarms/" + a.Value : "/"));
        }

        links["mobile"] = alarm is { } m ? scheme + "alarms/" + m.Value : scheme;
        return links;
    }

    private static string Limit(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }

        var chars = Math.Min(value.Length, maxBytes / 3);
        return value[..chars];
    }
}

/// <summary>A rendered message.</summary>
internal sealed record RenderedMessage(string? Subject, string Body, string? TextBody, string Culture);
