using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Contracts.Contacts;
using Watchpoint.Notifications.Contracts.Subscriptions;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels.Push;
using Watchpoint.Notifications.Internal.Channels.Webhook;
using Watchpoint.Notifications.Internal.Channels.Sms;
using Watchpoint.Notifications.Internal.Channels.Sms.Modem;
using Watchpoint.Notifications.Internal.Configuration;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Rosters;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Notifications.Internal.Templates;

namespace Watchpoint.Notifications;

/// <summary>REST endpoints of the notifications module (spec NOT §12).</summary>
public static class NotificationsEndpoints
{
    private const string View = NotificationObjectType.ViewPermission;
    private const string Edit = NotificationObjectType.EditPermission;
    private const string Subscribe = SubscriptionService.SubscribePermission;

    /// <summary>Maps the endpoints.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapNotificationsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var api = endpoints.MapGroup("/api/v1").WithTags("Notifications");

        api.MapGet("/notifications/messages", async (HttpContext http, [FromServices] INotificationService service, MessageStatus? status, ChannelKind? channel,
            Guid? alarmId, DateTimeOffset? from, DateTimeOffset? to, int? limit, string? cursor) =>
        {
            var page = await service.QueryAsync(new NotificationQuery(status, channel, alarmId is { } a ? AlarmId.From(a) : null, from, to),
                new PageRequest(limit ?? 100, cursor), http.RequestAborted).ConfigureAwait(false);
            return ApiResults.Page(page.Items, page.NextCursor);
        }).RequirePermission(View).WithPaging().Produces<PageDto<NotificationMessageDto>>().WithName("Notifications_ListMessages").WithSummary("Outbox and history of notification messages");

        api.MapPost("/notifications/messages/{id:guid}/retry", async (Guid id, HttpContext http, [FromServices] NotificationAdmin admin) =>
            HttpResults.From(await admin.RetryAsync(id, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), () => Results.NoContent()))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("Notifications_RetryMessage").WithSummary("Puts a dead letter back in the queue");

        api.MapDelete("/notifications/messages/{id:guid}", async (Guid id, HttpContext http, [FromServices] NotificationAdmin admin) =>
            HttpResults.From(await admin.DiscardAsync(id, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), () => Results.NoContent()))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("Notifications_DiscardMessage").WithSummary("Discards a dead letter");

        api.MapPost("/notifications/test", async (TestBody body, HttpContext http, [FromServices] NotificationAdmin admin) =>
            HttpResults.From(await admin.TestAsync(body.ChannelInstance ?? string.Empty, body.Address ?? string.Empty, http.CurrentUser().UserId, http.RequestAborted)
                .ConfigureAwait(false), ApiResults.Ok))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<ChannelTestResult>().WithName("Notifications_Test").WithSummary("Sends a test message through a channel instance");

        api.MapPost("/notifications/callbacks/{provider}", async (string provider, string? instance, Guid? message, HttpContext http, [FromServices] DeliveryReports reports) =>
        {
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync(http.RequestAborted).ConfigureAwait(false);
            var signature = http.Request.Headers[provider == SmsProviders.Twilio ? TwilioSmsProvider.SignatureHeader : WebhookSignature.Header].FirstOrDefault();
            return HttpResults.From(await reports.TakeAsync(provider, instance, message ?? Guid.Empty, body, signature, http.RequestAborted).ConfigureAwait(false), () => Results.NoContent());
        }).AllowAnonymous().WithMetadata(new RequestSizeLimitAttribute(64 * 1024)).Produces(StatusCodes.Status204NoContent).WithName("Notifications_Callback").WithSummary("Delivery status callback of a provider (signature validated)");

        MapChannels(api);
        MapPush(api);
        MapTemplates(api);
        MapContacts(api);
        MapRosters(api);
        MapSubscriptionsOfOthers(api);
        MapMe(api);
        return endpoints;
    }

    private static void MapChannels(RouteGroupBuilder api)
    {
        api.MapGet("/notification-channels", async (HttpContext http, [FromServices] NotificationConfigStore store) =>
            ApiResults.Items((await store.GetAsync(http.RequestAborted).ConfigureAwait(false)).Channels.Values.Select(ChannelDto.Of)))
            .RequirePermission(View).ConfigurationEndpoint().Produces<ItemsDto<ChannelDto>>().WithName("NotificationChannels_List").WithSummary("Channel instances");

        api.MapPost("/notification-channels", async (ChannelBody body, HttpContext http, [FromServices] NotificationConfigStore store, [FromServices] ChannelValidator validator, [FromServices] ChannelSecrets secrets) =>
            await SaveChannelAsync(Guid.CreateVersion7(), body, null, http, store, validator, secrets).ConfigureAwait(false))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<ChannelDto>(StatusCodes.Status201Created).WithName("NotificationChannels_Create").WithSummary("Creates a channel instance");

        api.MapPut("/notification-channels/{id:guid}", async (Guid id, ChannelBody body, HttpContext http, [FromServices] NotificationConfigStore store, [FromServices] ChannelValidator validator, [FromServices] ChannelSecrets secrets) =>
            await SaveChannelAsync(id, body, http.ExpectedVersion(), http, store, validator, secrets).ConfigureAwait(false))
            .RequirePermission(Edit).ConfigurationEndpoint().Versioned().Produces<ChannelDto>().Produces<ChannelDto>(StatusCodes.Status201Created).WithName("NotificationChannels_Update").WithSummary("Replaces a channel instance");

        api.MapDelete("/notification-channels/{id:guid}", async (Guid id, HttpContext http, [FromServices] NotificationConfigStore store, [FromServices] ChannelSecrets secrets) =>
        {
            var snapshot = await store.GetAsync(http.RequestAborted).ConfigureAwait(false);
            if (snapshot.Channels.Values.FirstOrDefault(c => c.Id == id) is not { } channel)
            {
                return HttpResults.Problem(Error.NotFound(NotificationErrors.ChannelNotFound, ("id", id)));
            }

            var deleted = await store.DeleteChannelAsync(id, http.RequestAborted).ConfigureAwait(false);
            if (!deleted.IsSuccess)
            {
                return HttpResults.Problem(deleted.Error);
            }

            await secrets.DeleteAsync(id, ChannelSecrets.Of(channel.Document), CancellationToken.None).ConfigureAwait(false);
            return Results.NoContent();
        }).RequirePermission(Edit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("NotificationChannels_Delete").WithSummary("Deletes a channel instance");
    }

    private static void MapPush(RouteGroupBuilder api)
    {
        api.MapGet("/notifications/push", async (HttpContext http, [FromServices] PushSite site, [FromServices] PushPhones phones) =>
            ApiResults.Ok(await StateAsync(site, phones, http.RequestAborted).ConfigureAwait(false)))
            .RequirePermission(View).ConfigurationEndpoint().Produces<PushStateDto>().WithName("NotificationPush_Get").WithSummary("How the site stands with the push relay");

        api.MapPost("/notifications/push/registration", async (PushRegistrationBody body, HttpContext http, [FromServices] PushSite site, [FromServices] PushPhones phones, [FromServices] PushKeeper keeper) =>
        {
            var registered = await site.RegisterAsync(body.Code ?? string.Empty, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            if (!registered.IsSuccess)
            {
                return HttpResults.Problem(registered.Error);
            }

            keeper.Wake();
            return ApiResults.Ok(await StateAsync(site, phones, CancellationToken.None).ConfigureAwait(false));
        }).RequirePermission(Edit).ConfigurationEndpoint().Produces<PushStateDto>().WithName("NotificationPush_Register").WithSummary("Registers the site at the push relay with a code of the licensing portal");
    }

    private static async Task<PushStateDto> StateAsync(PushSite site, PushPhones phones, CancellationToken ct)
    {
        var (known, (all, pending)) = (await site.GetAsync(ct).ConfigureAwait(false), await phones.CountAsync(ct).ConfigureAwait(false));
        return new PushStateDto(site.Configured, known?.RegisteredAt, known?.Problem, known?.ProblemSince, all, pending);
    }

    private static async Task<IResult> SaveChannelAsync(Guid id, ChannelBody body, long? expectedVersion, HttpContext http, NotificationConfigStore store, ChannelValidator validator, ChannelSecrets secrets)
    {
        List<SecretId> created = [];
        try
        {
            return await SaveChannelAsync(id, body, expectedVersion, http, store, validator, secrets, created).ConfigureAwait(false);
        }
        finally
        {
            await secrets.DeleteAsync(id, created, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // "created": new secrets that are to be deleted; none any more once the channel may have been stored with them.
    private static async Task<IResult> SaveChannelAsync(Guid id, ChannelBody body, long? expectedVersion, HttpContext http, NotificationConfigStore store, ChannelValidator validator,
        ChannelSecrets secrets, List<SecretId> created)
    {
        var document = body.Document;
        if (document is not null && body.Secrets is { Count: > 0 } values)
        {
            if (!(await secrets.StoreAsync(id, document, values, created, http.RequestAborted).ConfigureAwait(false)).TryGetValue(out document, out var error))
            {
                return HttpResults.Problem(error);
            }
        }

        var invalid = await validator.ValidateAsync(document, http.RequestAborted).ConfigureAwait(false);
        if (document is null || invalid.Count > 0)
        {
            return HttpResults.Problem(Invalid(invalid));
        }

        StoredChannel? existing = null;
        IReadOnlyList<SecretId> fresh = [.. created];
        created.Clear();
        var saved = await store.SaveChannelAsync(id, document, stored =>
        {
            existing = stored.Channels.Values.FirstOrDefault(c => c.Id == id);
            if (stored.Channels.TryGetValue(document.InstanceId, out var other) && other.Id != id)
            {
                return Invalid([new DocumentProblem("/instanceId", NotificationErrors.ChannelInvalid, "duplicate")]);
            }

            if (expectedVersion is { } expected && existing is not null && existing.Version != expected)
            {
                return NotificationConfigStore.Stale(expected, existing.Version);
            }

            IReadOnlyList<DocumentProblem> wrong = [.. ChannelSecrets.AskAgain(existing?.Document, document, fresh),
                .. ModemDesk.AlreadyUsed(document, stored.Channels.Values.Where(c => c.Id != id).Select(c => c.Document))];
            return wrong.Count > 0 ? Invalid(wrong) : null;
        }, http.RequestAborted).ConfigureAwait(false);
        if (!saved.IsSuccess)
        {
            created.AddRange(fresh); // Refused: nothing was stored with them.
            return HttpResults.Problem(saved.Error);
        }

        var channel = (await store.GetAsync(http.RequestAborted).ConfigureAwait(false)).Channels[document.InstanceId];
        await secrets.DeleteAsync(id, ChannelSecrets.Of(existing?.Document).Except(ChannelSecrets.Of(document)), CancellationToken.None).ConfigureAwait(false);
        return existing is null
            ? HttpResults.CreatedVersioned("/api/v1/notification-channels/" + id, ChannelDto.Of(channel), channel.Version)
            : HttpResults.Versioned(ChannelDto.Of(channel), channel.Version);

        static Error Invalid(IReadOnlyCollection<DocumentProblem> problems) => Error.Validation(NotificationErrors.ChannelInvalid,
            [.. problems.Select(p => FieldError.Create("/document" + p.Path, ErrorCode.FromTrusted(p.Code), ("reason", p.Reason)))]);
    }

    private static void MapTemplates(RouteGroupBuilder api)
    {
        api.MapGet("/notification-templates", async (HttpContext http, [FromServices] NotificationConfigStore store, [FromServices] DefaultTemplates defaults) =>
        {
            var overrides = (await store.GetAsync(http.RequestAborted).ConfigureAwait(false)).Templates.Values.Select(t => NotificationTemplateDto.Of(t.Id, t.Template, false));
            var shipped = defaults.All.Select(t => NotificationTemplateDto.Of(null, t, true));
            return ApiResults.Items(overrides.Concat(shipped));
        }).RequirePermission(View).ConfigurationEndpoint().Produces<ItemsDto<NotificationTemplateDto>>().WithName("NotificationTemplates_List").WithSummary("Template overrides and shipped defaults");

        api.MapPut("/notification-templates/{id:guid}", async (Guid id, TemplateDocument body, HttpContext http, [FromServices] TemplateService templates) =>
            HttpResults.From(await templates.SaveAsync(id, body.ToTemplate(0), http.RequestAborted).ConfigureAwait(false), t => ApiResults.Ok(NotificationTemplateDto.Of(id, t, false))))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<NotificationTemplateDto>().WithName("NotificationTemplates_Save").WithSummary("Creates or replaces a template override (validated)");

        api.MapDelete("/notification-templates/{id:guid}", async (Guid id, HttpContext http, [FromServices] NotificationConfigStore store) =>
            HttpResults.From(await store.DeleteTemplateAsync(id, http.RequestAborted).ConfigureAwait(false), () => Results.NoContent()))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("NotificationTemplates_Delete").WithSummary("Deletes a template override (the default applies again)");

        api.MapPost("/notification-templates/preview", (PreviewBody body, [FromServices] TemplateService templates, [FromServices] DefaultTemplates defaults) =>
            body.Template is not { } template
                ? HttpResults.Problem(Error.Validation(NotificationErrors.TemplateInvalid, [FieldError.Create("/template", ErrorCode.FromTrusted(NotificationErrors.TemplateInvalid))]))
                : HttpResults.From(templates.Preview(template.ToTemplate(0), body.Sample, body.Model, body.Cultures ?? [.. defaults.Cultures.Order(StringComparer.Ordinal)]),
                    ApiResults.Items))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<ItemsDto<TemplatePreviewDto>>().WithName("NotificationTemplates_Preview").WithSummary("Renders a template per culture with real data");
    }

    private static void MapContacts(RouteGroupBuilder api)
    {
        api.MapGet("/notification-contacts", async (HttpContext http, [FromServices] ContactService contacts) =>
            ApiResults.Items(await contacts.ListAsync(http.RequestAborted).ConfigureAwait(false)))
            .RequirePermission(View).ConfigurationEndpoint().Produces<ItemsDto<ExternalContact>>().WithName("NotificationContacts_List").WithSummary("External contacts");

        api.MapGet("/notification-contacts/{id:guid}", async (Guid id, HttpContext http, [FromServices] ContactService contacts) =>
            HttpResults.From(await contacts.GetAsync(new ContactId(id), http.RequestAborted).ConfigureAwait(false), c => HttpResults.Versioned(c, c.Version)))
            .RequirePermission(View).ConfigurationEndpoint().Produces<ExternalContact>().WithName("NotificationContacts_Get").WithSummary("An external contact");

        api.MapPost("/notification-contacts", async (ContactDocument body, HttpContext http, [FromServices] ContactService contacts) =>
        {
            var id = ContactId.New();
            return HttpResults.From(await contacts.SaveAsync(id, body, null, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false),
                c => HttpResults.CreatedVersioned("/api/v1/notification-contacts/" + id.Value, c, c.Version));
        }).RequirePermission(Edit).ConfigurationEndpoint().Produces<ExternalContact>(StatusCodes.Status201Created).WithName("NotificationContacts_Create").WithSummary("Creates an external contact");

        api.MapPut("/notification-contacts/{id:guid}", async (Guid id, ContactDocument body, HttpContext http, [FromServices] ContactService contacts) =>
            HttpResults.From(await contacts.SaveAsync(new ContactId(id), body, http.ExpectedVersion() ?? -1, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false),
                c => HttpResults.Versioned(c, c.Version)))
            .RequirePermission(Edit).ConfigurationEndpoint().Versioned().Produces<ExternalContact>().WithName("NotificationContacts_Update").WithSummary("Replaces an external contact");

        api.MapDelete("/notification-contacts/{id:guid}", async (Guid id, HttpContext http, [FromServices] ContactService contacts) =>
            HttpResults.From(await contacts.DeleteAsync(new ContactId(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), () => Results.NoContent()))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("NotificationContacts_Delete").WithSummary("Deletes an external contact");
    }

    private static void MapRosters(RouteGroupBuilder api)
    {
        api.MapGet("/rosters", async (HttpContext http, [FromServices] RosterService rosters) =>
            ApiResults.Items((await rosters.ListAsync(http.RequestAborted).ConfigureAwait(false)).Select(RosterDto.Of)))
            .RequirePermission(View).ConfigurationEndpoint().Produces<ItemsDto<RosterDto>>().WithName("Rosters_List").WithSummary("On-call rosters");

        api.MapGet("/rosters/{id:guid}", async (Guid id, HttpContext http, [FromServices] RosterService rosters) =>
            HttpResults.From(await rosters.GetAsync(new RosterId(id), http.RequestAborted).ConfigureAwait(false), r => HttpResults.Versioned(RosterDto.Of(r), r.Version)))
            .RequirePermission(View).ConfigurationEndpoint().Produces<RosterDto>().WithName("Rosters_Get").WithSummary("An on-call roster");

        api.MapPost("/rosters", async (RosterDocument body, HttpContext http, [FromServices] RosterService rosters) =>
        {
            var id = RosterId.New();
            return HttpResults.From(await rosters.SaveAsync(id, body, 0, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false),
                r => HttpResults.CreatedVersioned("/api/v1/rosters/" + id.Value, RosterDto.Of(r), r.Version));
        }).RequirePermission(Edit).ConfigurationEndpoint().Produces<RosterDto>(StatusCodes.Status201Created).WithName("Rosters_Create").WithSummary("Creates an on-call roster");

        api.MapPut("/rosters/{id:guid}", async (Guid id, RosterDocument body, HttpContext http, [FromServices] RosterService rosters) =>
            HttpResults.From(await rosters.SaveAsync(new RosterId(id), body, http.ExpectedVersion() ?? -1, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false),
                r => HttpResults.Versioned(RosterDto.Of(r), r.Version)))
            .RequirePermission(Edit).ConfigurationEndpoint().Versioned().Produces<RosterDto>().WithName("Rosters_Update").WithSummary("Replaces an on-call roster");

        api.MapDelete("/rosters/{id:guid}", async (Guid id, HttpContext http, [FromServices] RosterService rosters) =>
            HttpResults.From(await rosters.DeleteAsync(new RosterId(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), () => Results.NoContent()))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("Rosters_Delete").WithSummary("Deletes an on-call roster");

        api.MapGet("/rosters/{id:guid}/on-duty", async (Guid id, DateTimeOffset? at, HttpContext http, [FromServices] RosterService rosters) =>
            HttpResults.From(await rosters.OnDutyAsync(new RosterId(id), at, http.RequestAborted).ConfigureAwait(false), ApiResults.Ok))
            .RequirePermission(View).Produces<OnDutyDto>().WithName("Rosters_OnDuty").WithSummary("Who is on duty in a roster, now or at an instant");

        api.MapGet("/rosters/{id:guid}/plan", async (Guid id, DateOnly from, DateOnly to, HttpContext http, [FromServices] RosterService rosters) =>
            HttpResults.From(await rosters.PlanAsync(new RosterId(id), from, to, http.RequestAborted).ConfigureAwait(false), ApiResults.Ok))
            .RequirePermission(View).Produces<DutyPlanDto>().WithName("Rosters_Plan").WithSummary("Who is on duty in a roster on some days (at most 62), with the gaps");
    }

    private static void MapSubscriptionsOfOthers(RouteGroupBuilder api)
    {
        api.MapGet("/users/{user:guid}/subscriptions", async (Guid user, HttpContext http, [FromServices] SubscriptionService subscriptions, [FromServices] QuietCalendars calendars) =>
            HttpResults.From(await subscriptions.ListAsync(http.CurrentUser().UserId, UserId.From(user), http.RequestAborted).ConfigureAwait(false),
                s => ApiResults.Items(s.Select(x => SubscriptionDto.Of(x, calendars)))))
            .RequirePermission(Edit).Produces<ItemsDto<SubscriptionDto>>().WithName("Subscriptions_List").WithSummary("Subscriptions of a user");

        api.MapPost("/users/{user:guid}/subscriptions", async (Guid user, SubscriptionBody body, HttpContext http, [FromServices] SubscriptionService subscriptions, [FromServices] QuietCalendars calendars) =>
            HttpResults.From(await subscriptions.SaveAsync(http.CurrentUser().UserId, body.ToSubscription(SubscriptionId.New(), UserId.From(user)), http.RequestAborted).ConfigureAwait(false),
                s => Results.Json(SubscriptionDto.Of(s, calendars), ApiJson.Options, statusCode: StatusCodes.Status201Created)))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<SubscriptionDto>(StatusCodes.Status201Created).WithName("Subscriptions_Create").WithSummary("Creates a subscription for a user");

        api.MapPut("/users/{user:guid}/subscriptions/{id:guid}", async (Guid user, Guid id, SubscriptionBody body, HttpContext http, [FromServices] SubscriptionService subscriptions,
            [FromServices] QuietCalendars calendars) =>
            HttpResults.From(await subscriptions.SaveAsync(http.CurrentUser().UserId, body.ToSubscription(new SubscriptionId(id), UserId.From(user)), http.RequestAborted).ConfigureAwait(false),
                s => ApiResults.Ok(SubscriptionDto.Of(s, calendars))))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<SubscriptionDto>().WithName("Subscriptions_Update").WithSummary("Replaces a subscription of a user");

        api.MapDelete("/users/{user:guid}/subscriptions/{id:guid}", async (Guid user, Guid id, HttpContext http, [FromServices] SubscriptionService subscriptions) =>
            HttpResults.From(await subscriptions.DeleteAsync(http.CurrentUser().UserId, UserId.From(user), new SubscriptionId(id), http.RequestAborted).ConfigureAwait(false),
                () => Results.NoContent()))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("Subscriptions_Delete").WithSummary("Deletes a subscription of a user");
    }

    private static void MapMe(RouteGroupBuilder api)
    {
        api.MapGet("/me/subscriptions", async (HttpContext http, [FromServices] SubscriptionService subscriptions, [FromServices] QuietCalendars calendars) =>
            HttpResults.From(await subscriptions.ListAsync(http.CurrentUser().UserId, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false),
                s => ApiResults.Items(s.Select(x => SubscriptionDto.Of(x, calendars)))))
            .RequirePermission(Subscribe).Produces<ItemsDto<SubscriptionDto>>().WithName("Subscriptions_ListMine").WithSummary("Own subscriptions");

        api.MapPost("/me/subscriptions", async (SubscriptionBody body, HttpContext http, [FromServices] SubscriptionService subscriptions, [FromServices] QuietCalendars calendars) =>
        {
            var me = http.CurrentUser().UserId;
            return HttpResults.From(await subscriptions.SaveAsync(me, body.ToSubscription(SubscriptionId.New(), me), http.RequestAborted).ConfigureAwait(false),
                s => Results.Json(SubscriptionDto.Of(s, calendars), ApiJson.Options, statusCode: StatusCodes.Status201Created));
        }).RequirePermission(Subscribe).Produces<SubscriptionDto>(StatusCodes.Status201Created).WithName("Subscriptions_CreateMine").WithSummary("Creates an own subscription");

        api.MapPut("/me/subscriptions/{id:guid}", async (Guid id, SubscriptionBody body, HttpContext http, [FromServices] SubscriptionService subscriptions, [FromServices] QuietCalendars calendars) =>
        {
            var me = http.CurrentUser().UserId;
            return HttpResults.From(await subscriptions.SaveAsync(me, body.ToSubscription(new SubscriptionId(id), me), http.RequestAborted).ConfigureAwait(false),
                s => ApiResults.Ok(SubscriptionDto.Of(s, calendars)));
        }).RequirePermission(Subscribe).Produces<SubscriptionDto>().WithName("Subscriptions_UpdateMine").WithSummary("Replaces an own subscription");

        api.MapDelete("/me/subscriptions/{id:guid}", async (Guid id, HttpContext http, [FromServices] SubscriptionService subscriptions) =>
            HttpResults.From(await subscriptions.DeleteAsync(http.CurrentUser().UserId, http.CurrentUser().UserId, new SubscriptionId(id), http.RequestAborted).ConfigureAwait(false),
                () => Results.NoContent()))
            .RequirePermission(Subscribe).Produces(StatusCodes.Status204NoContent).WithName("Subscriptions_DeleteMine").WithSummary("Deletes an own subscription");

        api.MapGet("/me/notification-settings", async (HttpContext http, [FromServices] NotificationConfigStore store, [FromServices] QuietCalendars calendars) =>
            ApiResults.Ok(UserNotificationSettingsDto.Of((await store.GetAsync(http.RequestAborted).ConfigureAwait(false)).SettingsOf(http.CurrentUser().UserId), calendars)))
            .RequireAuthentication().Produces<UserNotificationSettingsDto>().WithName("NotificationSettings_GetMine").WithSummary("Own quiet hours and preferred channels");

        api.MapPut("/me/notification-settings", async (UserNotificationSettings body, HttpContext http, [FromServices] NotificationConfigStore store, [FromServices] QuietCalendars calendars) =>
        {
            if (calendars.Refusal(body.QuietCalendar) is { } missing)
            {
                return HttpResults.Problem(missing);
            }

            await store.SaveUserSettingsAsync(http.CurrentUser().UserId, body, http.RequestAborted).ConfigureAwait(false);
            return ApiResults.Ok(UserNotificationSettingsDto.Of(body, calendars));
        }).RequireAuthentication().Produces<UserNotificationSettingsDto>().WithName("NotificationSettings_SetMine").WithSummary("Sets own quiet hours and preferred channels");

        api.MapPost("/me/contact-verification", async (VerificationBody body, HttpContext http, [FromServices] ContactVerification verification) =>
            HttpResults.From(await verification.StartAsync(http.CurrentUser().UserId, body.Channel, http.RequestAborted).ConfigureAwait(false), () => Results.Accepted()))
            .RequireAuthentication().Produces(StatusCodes.Status202Accepted).WithName("ContactVerification_Start").WithSummary("Sends a verification code to the own e-mail address or phone");

        api.MapPost("/me/contact-verification/confirm", async (VerificationBody body, HttpContext http, [FromServices] ContactVerification verification) =>
            HttpResults.From(await verification.ConfirmAsync(http.CurrentUser().UserId, body.Channel, body.Code ?? string.Empty, http.RequestAborted).ConfigureAwait(false),
                () => Results.NoContent()))
            .RequireAuthentication().Produces(StatusCodes.Status204NoContent).WithName("ContactVerification_Confirm").WithSummary("Confirms the own e-mail address or phone with the code");
    }

    internal sealed record RosterDto(Guid Id, string Name, string? TimeZone, IReadOnlyList<RosterEntryDocument> Entries, IReadOnlyList<RecipientDocument> Fallback, long Version)
    {
        public static RosterDto Of(StoredRoster r) => new(r.Id.Value, r.Document.Name, r.Document.TimeZone, r.Document.Entries ?? [], r.Document.Fallback ?? [], r.Version);
    }

    /// <summary>The code of the licensing portal.</summary>
    /// <param name="Code">The text, as it was pasted.</param>
    internal sealed record PushRegistrationBody(string? Code);

    /// <summary>How the site stands with the push relay.</summary>
    /// <param name="Available">Whether the settings name a relay.</param>
    /// <param name="RegisteredAt">When the site registered; without it, it is not registered.</param>
    /// <param name="Problem">What is wrong, a code of <c>notifications.push.*</c>.</param>
    /// <param name="ProblemSince">Since when.</param>
    /// <param name="Phones">The phones of all users.</param>
    /// <param name="Pending">Those that the relay does not know yet.</param>
    internal sealed record PushStateDto(bool Available, DateTimeOffset? RegisteredAt, string? Problem, DateTimeOffset? ProblemSince, int Phones, int Pending);

    internal sealed record TestBody(string? ChannelInstance, string? Address);

    /// <summary>A channel to save.</summary>
    /// <param name="Document">The document.</param>
    /// <param name="Secrets">New values of secrets by field, e.g. <c>/sms/secret</c>; the others stay.</param>
    internal sealed record ChannelBody(ChannelDocument? Document, IReadOnlyDictionary<string, string>? Secrets = null);

    internal sealed record ChannelDto(Guid Id, ChannelDocument Document, long Version)
    {
        public static ChannelDto Of(StoredChannel c) => new(c.Id, c.Document, c.Version);
    }

    internal sealed record NotificationTemplateDto(Guid? Id, string Key, string Kind, ChannelKind Channel, string Culture, string? Subject, string Body, TemplateFormat Format, bool Shipped, long Version)
    {
        public static NotificationTemplateDto Of(Guid? id, NotificationTemplate t, bool shipped) => new(id, t.Key, t.Kind.Value, t.Channel, t.Culture, t.Subject, t.Body, t.Format, shipped, t.Version);
    }

    internal sealed record PreviewBody(TemplateDocument? Template, string? Sample, JsonElement? Model, IReadOnlyList<string>? Cultures);

    internal sealed record SubscriptionBody(IReadOnlyList<string> Kinds, SubscriptionFilterDocument? Filter, IReadOnlyList<ChannelKind>? Channels, string? QuietCalendar, bool Enabled = true)
    {
        public Subscription ToSubscription(SubscriptionId id, UserId user)
        {
            var f = Filter ?? new SubscriptionFilterDocument();
            return new Subscription(id, user, [.. (Kinds ?? []).Select(k => new NotificationKind(k))],
                new SubscriptionFilter(f.MinPriority, [.. (f.Locations ?? []).Select(LocationId.From)], f.Categories ?? [], f.DeviceTypes ?? []),
                Channels ?? [ChannelKind.Email], QuietCalendar, Enabled);
        }
    }

    /// <summary>A user's settings, and whether their quiet hours count as none because the calendar does not exist any more (NOT §4.2).</summary>
    internal sealed record UserNotificationSettingsDto(string? QuietCalendar, bool? DeliverLater, IReadOnlyDictionary<string, IReadOnlyList<ChannelKind>>? PreferredChannels, bool QuietCalendarMissing)
    {
        public static UserNotificationSettingsDto Of(UserNotificationSettings s, QuietCalendars calendars) => new(s.QuietCalendar, s.DeliverLater, s.PreferredChannels, calendars.IsMissing(s.QuietCalendar));
    }

    internal sealed record SubscriptionDto(Guid Id, IReadOnlyList<string> Kinds, SubscriptionFilterDocument Filter, IReadOnlyList<ChannelKind> Channels, string? QuietCalendar, bool Enabled,
        bool QuietCalendarMissing)
    {
        public static SubscriptionDto Of(Subscription s, QuietCalendars calendars) => new(s.Id.Value, [.. s.Kinds.Select(k => k.Value)],
            new SubscriptionFilterDocument(s.Filter.MinPriority, [.. s.Filter.Locations.Select(l => l.Value)], s.Filter.Categories, s.Filter.DeviceTypes),
            s.Channels, s.QuietCalendar, s.Enabled, calendars.IsMissing(s.QuietCalendar));
    }

    internal sealed record VerificationBody(ChannelKind Channel, string? Code);
}
