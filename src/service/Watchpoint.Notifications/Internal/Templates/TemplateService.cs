using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal.Adapters;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Templates;

/// <summary>A rendered preview in one culture.</summary>
/// <param name="Culture">The culture.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Body">The body.</param>
/// <param name="SmsEncoding">For SMS: <c>gsm7</c> or <c>ucs2</c>.</param>
/// <param name="SmsSegments">For SMS: the number of parts.</param>
internal sealed record TemplatePreviewDto(string Culture, string? Subject, string Body, string? SmsEncoding, int? SmsSegments);

/// <summary>
/// Template overrides and their preview (spec NOT §6.1, §6.3): a template is saved only when it validates (unknown placeholders reported with
/// their line); the preview renders it per culture with real data — the latest alarm or a given one for alarm kinds, a given model otherwise.
/// </summary>
internal sealed class TemplateService(NotificationConfigStore store, ITemplateRenderer renderer, MessageFactory messages, AlarmModel alarms, IAlarmQuery? query = null)
{
    public static Error? Invalid(IReadOnlyList<TemplateProblem> problems) => problems.Count == 0
        ? null
        : Error.Validation(NotificationErrors.TemplateInvalid,
            [.. problems.Select(p => FieldError.Create("/body", ErrorCode.FromTrusted(NotificationErrors.TemplateInvalid), ("placeholder", p.Placeholder), ("line", p.Line), ("reason", p.Reason)))]);

    public async Task<Result<NotificationTemplate>> SaveAsync(Guid id, NotificationTemplate template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (Invalid(renderer.Validate(template)) is { } invalid)
        {
            return invalid;
        }

        var saved = await store.SaveTemplateAsync(id, template, ct).ConfigureAwait(false);
        return saved.IsSuccess ? template : saved.Error;
    }

    public Result<IReadOnlyList<TemplatePreviewDto>> Preview(NotificationTemplate template, string? sample, JsonElement? model, IReadOnlyList<string> cultures)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(cultures);
        if (Invalid(renderer.Validate(template)) is { } invalid)
        {
            return invalid;
        }

        NotificationRequest request;
        if (template.Kind.IsAlarm && model is null)
        {
            if (Sample(sample) is not { } alarm)
            {
                return Error.Unprocessable(NotificationErrors.PreviewNoSample);
            }

            request = new NotificationRequest(template.Kind, [], null, null, NotificationsJson.Element(alarms.Build(alarm)), PriorityMap.FromAlarm(alarm.Priority),
                alarms.Context(alarm, new NotificationIssuer("Notifications")));
        }
        else
        {
            request = new NotificationRequest(template.Kind, [], null, null, model ?? JsonDocument.Parse("{}").RootElement.Clone(), NotificationPriority.Normal,
                new NotificationContext(Guid.CreateVersion7(), new NotificationIssuer("Notifications")));
        }

        var result = new List<TemplatePreviewDto>();
        foreach (var culture in cultures)
        {
            var recipient = new ResolvedRecipient("preview", "address", null, "Preview", null, false, null, false, null, culture, "UTC", [template.Channel], null, null);
            var rendered = renderer.Render(template with { Culture = culture }, messages.Complete(request, recipient, culture), new RenderTarget(culture, "UTC"));
            var sms = template.Channel == ChannelKind.Sms ? SmsSegments.Of(rendered.Body) : null;
            result.Add(new TemplatePreviewDto(culture, rendered.Subject, rendered.Body, sms?.Encoding, sms?.Segments));
        }

        return result;
    }

    private Alarm? Sample(string? sample)
    {
        if (query is null)
        {
            return null;
        }

        if (sample is { } text && Guid.TryParse(text, out var id))
        {
            return query.Get(AlarmId.From(id)).TryGetValue(out var alarm, out _) ? alarm : null;
        }

        return query.GetActive(AlarmFilter.All, WholeSite.Instance).OrderByDescending(a => a.RaisedAt).FirstOrDefault();
    }

    /// <summary>The scope of the preview: configurators preview with any alarm.</summary>
    private sealed class WholeSite : Watchpoint.Api.Contracts.IVisibleScope
    {
        public static WholeSite Instance { get; } = new();

        public bool IsEverything => true;

        public IReadOnlySet<DeviceId>? Devices => null;
    }
}
