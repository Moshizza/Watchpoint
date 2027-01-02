using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Rosters;
using Watchpoint.Notifications.Internal.Configuration;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Rosters;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Notifications.Internal.Routing;

/// <summary>
/// The router (spec NOT §4): deduplicates, applies the maintenance policy, expands recipients and subscriptions, checks alarm visibility,
/// picks channels and addresses, applies quiet hours, renders, and stores the request with its messages in one transaction; then wakes the
/// workers.
/// </summary>
internal sealed partial class NotificationRouter(
    OutboxStore outbox,
    NotificationConfigStore config,
    RecipientResolver recipients,
    SubscriptionMatcher subscriptions,
    AlarmVisibility visibility,
    QuietHours quietHours,
    MessageFactory messages,
    VerifiedAddresses verified,
    OutboxSignal signal,
    IRightsEvaluator rights,
    IOptions<NotificationsOptions> options,
    TimeProvider time,
    ILogger<NotificationRouter> logger,
    UnreachedReport unreached,
    IMaintenanceStatus? maintenance = null,
    IOnCallResolver? rosters = null) : INotificationService
{
    public const string EditPermission = "config.notifications.edit";

    /// <inheritdoc />
    public Task<Result<NotificationTicket>> SendAsync(NotificationRequest request, CancellationToken ct) => SendAsync(request, null, ct);

    /// <summary>Routes a request, or the next call of a roster.</summary>
    /// <param name="request">The request.</param>
    /// <param name="call">The call, with who is still to be called; subscribers were told with the first one.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The ticket.</returns>
    internal async Task<Result<NotificationTicket>> SendAsync(NotificationRequest request, RosterPlan? call, CancellationToken ct)
    {
        if (Validate(request) is { } invalid)
        {
            return invalid;
        }

        var now = time.GetUtcNow();
        var requestId = request.Id ?? Guid.CreateVersion7();

        // 1. Deduplicate.
        if (request.Id is not null && await outbox.HasRequestAsync(requestId, ct).ConfigureAwait(false))
        {
            return new NotificationTicket(requestId, 0, Duplicate: true);
        }

        if (request.DeduplicationKey is { } key && await outbox.SeenAsync(key, now - options.Value.DedupWindow, ct).ConfigureAwait(false))
        {
            return new NotificationTicket(requestId, 0, Duplicate: true);
        }

        var record = new RequestRecord
        {
            Id = requestId,
            Kind = request.Kind.Value,
            TemplateKey = request.TemplateKey,
            Model = request.Model.ValueKind == JsonValueKind.Undefined ? "{}" : request.Model.GetRawText(),
            Priority = (short)request.Priority,
            Context = NotificationsJson.Serialize(request.Context),
            DedupKey = request.DeduplicationKey,
            CreatedAt = now,
        };

        // 2. Maintenance policy.
        if ((request.Maintenance is { } then ? then.Mode : MaintenanceNow.Of(maintenance, request.Context.DeviceId, request.Context.LocationId)) is { } mode && Blocked(request, mode))
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                NotificationsLog.SuppressedByMaintenance(logger, requestId, request.Kind.Value, mode);
            }

            return await outbox.EnqueueAsync(record, [], ct).ConfigureAwait(false)
                ? new NotificationTicket(requestId, 0, Suppressed: 1)
                : new NotificationTicket(requestId, 0, Duplicate: true);
        }

        var snapshot = await config.GetAsync(ct).ConfigureAwait(false);
        var matched = call is null ? subscriptions.Match(snapshot.Subscriptions, request).ToList() : [];
        var plans = call is null ? await PlansAsync(request, now, ct).ConfigureAwait(false) : [call];
        var users = recipients.Users(request.Recipients.Concat(plans.SelectMany(p => p.Turns).SelectMany(t => t))).Concat(matched.Select(s => s.User.Value)).ToList();
        var verifiedSet = await verified.GetAsync(users, request.Kind == NotificationKind.ContactVerification, ct).ConfigureAwait(false);

        // 3. Expand recipients, then add the subscribers (their own channels and quiet calendar).
        var debug = logger.IsEnabled(LogLevel.Debug);
        void Skip(string who, string why)
        {
            if (debug)
            {
                NotificationsLog.RecipientSkipped(logger, requestId, who, null, why);
            }
        }

        var resolved = recipients.Resolve(request.Recipients, request.Kind, snapshot, verifiedSet, now, Skip).ToList();
        var seen = resolved.Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var subscription in matched)
        {
            if (recipients.ForUser(subscription.User, request.Kind, snapshot, verifiedSet, now, out _) is { } subscriber && seen.Add(subscriber.Key))
            {
                resolved.Add(subscriber with
                {
                    Channels = subscription.Channels,
                    QuietCalendar = subscription.QuietCalendar ?? subscriber.QuietCalendar,
                });
            }
        }

        // 4. Visibility of alarms: notifications never leak alarms a user could not see.
        bool Sees(ResolvedRecipient r)
        {
            var sees = !request.Kind.IsAlarm || r.User is not { } user || visibility.CanSee(user, request.Context, now);
            if (!sees)
            {
                Skip(r.Key, "not_visible");
            }

            return sees;
        }

        resolved.RemoveAll(r => !Sees(r));

        // 5. Per recipient × channel: address, quiet hours, render.
        var rows = new List<MessageRecord>();
        var others = new Dictionary<string, List<ChannelKind>>(StringComparer.Ordinal);
        void AddMessages(ResolvedRecipient recipient)
        {
            var channels = request.Channels ?? recipient.Channels;
            // Critical fallback candidates (spec NOT §7): the recipient's other channels with an address, e-mail → SMS → push by default.
            var usable = recipient.Channels.Concat([ChannelKind.Email, ChannelKind.Sms, ChannelKind.Push]).Distinct()
                .Where(c => !channels.Contains(c) && request.Kind != NotificationKind.ContactVerification && recipient.AddressFor(c) is not null).ToList();
            others[recipient.Key] = usable;
            foreach (var channel in channels)
            {
                if (recipient.AddressFor(channel, request.Kind == NotificationKind.ContactVerification) is not { } address)
                {
                    if (debug)
                    {
                        NotificationsLog.RecipientSkipped(logger, requestId, recipient.Key, channel, "no_address");
                    }

                    continue;
                }

                var instance = MessageFactory.Instance(snapshot, channel, address);
                var quiet = quietHours.Decide(recipient.QuietCalendar, recipient.DeliverLater, request.Kind, request.Priority, now);
                var rendered = messages.Render(request, recipient, channel, instance, snapshot);
                if (rendered is null)
                {
                    if (debug)
                    {
                        NotificationsLog.RecipientSkipped(logger, requestId, recipient.Key, channel, "no_template");
                    }

                    continue;
                }

                var fallback = request.Priority == NotificationPriority.Critical ? usable : [];
                var status = !quiet.Deliver ? MessageStatus.Suppressed : instance is null ? MessageStatus.Failed : MessageStatus.Queued;
                rows.Add(new MessageRecord
                {
                    Id = Guid.CreateVersion7(),
                    RequestId = requestId,
                    Kind = request.Kind.Value,
                    RecipientKind = recipient.Kind,
                    RecipientId = recipient.Id,
                    RecipientLabel = recipient.Label,
                    Address = address,
                    Channel = (short)channel,
                    ChannelInstance = instance?.Document.InstanceId,
                    Culture = rendered.Culture,
                    TimeZone = recipient.TimeZone,
                    QuietCalendar = channel == ChannelKind.Push ? recipient.QuietCalendar : null,
                    Subject = rendered.Subject,
                    Body = rendered.Body,
                    TextBody = rendered.TextBody,
                    Priority = (short)request.Priority,
                    Status = (short)status,
                    NextAttemptAt = status == MessageStatus.Queued ? quiet.NotBefore ?? now : null,
                    Error = status switch
                    {
                        MessageStatus.Suppressed => "quiet_hours",
                        MessageStatus.Failed => NotificationErrors.ChannelUnavailable,
                        _ => null,
                    },
                    AlarmId = request.Context.AlarmId?.Value,
                    DeviceId = request.Context.DeviceId?.Value,
                    AlarmPartition = request.Context.AlarmPartition,
                    FallbackChannels = fallback.Count > 0 ? NotificationsJson.Serialize(fallback) : null,
                    Attachments = channel == ChannelKind.Email && request.Attachments is { Count: > 0 } files
                        ? NotificationsJson.Serialize(files.Select(f => f.Value).ToList())
                        : null,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
        }

        resolved.ForEach(AddMessages);

        // Rosters: turn by turn until somebody can be reached; the fallback is the last turn (§10). Who is on duty has no quiet hours.
        var queuedFor = new HashSet<string>(rows.Where(r => r.Status == (short)MessageStatus.Queued).Select(RecipientKey), StringComparer.Ordinal);
        var next = new List<RosterCallRecord>();
        foreach (var plan in plans)
        {
            for (var turn = 0; turn < plan.Turns.Count; turn++)
            {
                var called = recipients.Resolve(plan.Turns[turn], request.Kind, snapshot, verifiedSet, now, Skip).Where(Sees).ToList();
                foreach (var person in called.Where(p => !queuedFor.Contains(p.Key)))
                {
                    var from = rows.Count;
                    AddMessages(person with { QuietCalendar = null });
                    resolved.Add(person);
                    if (rows.Skip(from).Any(r => r.Status == (short)MessageStatus.Queued))
                    {
                        queuedFor.Add(person.Key);
                    }
                }

                if (called.Exists(p => queuedFor.Contains(p.Key)))
                {
                    if (WaitsForSomebody(request.Kind))
                    {
                        // Also the messages these people get for another reason: the next call counts on them.
                        var keys = called.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
                        foreach (var row in rows.Where(r => keys.Contains(RecipientKey(r))))
                        {
                            row.OnDuty = true;
                            row.FallbackChannels = others.GetValueOrDefault(RecipientKey(row)) is { Count: > 0 } more ? NotificationsJson.Serialize(more) : null;
                        }
                    }

                    if (turn + 1 < plan.Turns.Count && request.Context.AlarmId is { } alarmCalled && WaitsForSomebody(request.Kind))
                    {
                        next.Add(RosterCalls.Next(plan.Origin ?? requestId, requestId, alarmCalled, now, plan.Step, request.Channels,
                            [.. called.Select(p => p.Key).Where(queuedFor.Contains)], [.. plan.Turns.Skip(turn + 1)]));
                    }

                    break;
                }
            }
        }

        // 6. Enqueue (one transaction), wake the workers. Quiet hours are the recipient's own choice: they do not count as
        // reaching nobody, unless a roster was asked, which has none.
        if (request.Kind.IsAlarm && !rows.Exists(r => r.Status == (short)MessageStatus.Queued)
            && (rows.Count == 0 || rows.Exists(r => r.Status == (short)MessageStatus.Failed) || call is not null || request.Recipients.Any(r => r is RecipientRef.Roster)))
        {
            record.Unreached = resolved.Count == 0 ? UnreachedReport.NoRecipient : rows.Count == 0 ? UnreachedReport.NoAddress : UnreachedReport.NoChannel;
        }

        if (!await outbox.EnqueueAsync(record, rows, ct, next).ConfigureAwait(false))
        {
            return new NotificationTicket(requestId, 0, Duplicate: true);
        }

        foreach (var instance in rows.Where(r => r.Status == (short)MessageStatus.Queued).Select(r => r.ChannelInstance!).Distinct(StringComparer.Ordinal))
        {
            signal.Notify(instance);
        }

        if (record.Unreached is { } reason && request.Context.AlarmId is { } alarm)
        {
            await unreached.PostAsync(alarm, request.Context.DeviceId, reason, ct).ConfigureAwait(false);
        }

        var queued = rows.Count(r => r.Status == (short)MessageStatus.Queued);
        NotificationsLog.Routed(logger, requestId, request.Kind.Value, queued);
        return new NotificationTicket(requestId, queued, Suppressed: rows.Count(r => r.Status == (short)MessageStatus.Suppressed));
    }

    private static string RecipientKey(MessageRecord m) => RecipientKey(m.RecipientKind, m.RecipientId, m.Channel, m.Address);

    /// <summary>The key of the recipient of a message (<see cref="ResolvedRecipient.Key"/>).</summary>
    internal static string RecipientKey(string kind, Guid? id, short channel, string address) =>
        id is { } known ? kind + ":" + known : ((ChannelKind)channel).ToString().ToLowerInvariant() + ":" + address;

    private static bool WaitsForSomebody(NotificationKind kind) => kind == NotificationKind.AlarmRaised || kind == NotificationKind.AlarmEscalated;

    /// <summary>Who the rosters of a request call. In turns only for an alarm that waits for somebody: a message that it is over goes to all of them at once.</summary>
    private async Task<IReadOnlyList<RosterPlan>> PlansAsync(NotificationRequest request, DateTimeOffset now, CancellationToken ct)
    {
        var plans = new List<RosterPlan>();
        foreach (var roster in request.Recipients.OfType<RecipientRef.Roster>())
        {
            if (rosters is null || await rosters.AtAsync(roster.Id, now, ct).ConfigureAwait(false) is not { } duty)
            {
                NotificationsLog.RosterUnknown(logger, roster.Id.Value);
                continue;
            }

            var step = WaitsForSomebody(request.Kind) ? roster.Step : null;
            IEnumerable<IReadOnlyList<RecipientRef>> turns = step is null ? [duty.OnDuty] : duty.OnDuty.Select(p => (IReadOnlyList<RecipientRef>)[p]);
            plans.Add(new RosterPlan([.. turns, duty.Fallback], step));
        }

        return plans;
    }

    /// <inheritdoc />
    public async Task<Page<NotificationMessageDto>> QueryAsync(NotificationQuery query, PageRequest page, CancellationToken ct)
    {
        var rows = await outbox.QueryAsync(query, page, ct).ConfigureAwait(false);
        return new Page<NotificationMessageDto>([.. rows.Items.Select(ToDto)], rows.NextCursor);
    }

    internal static NotificationMessageDto ToDto(MessageRecord m) => new(
        m.Id, m.RequestId, m.Kind, m.RecipientKind, m.RecipientId, m.RecipientLabel, m.Address, (ChannelKind)m.Channel, m.ChannelInstance, m.Subject,
        (NotificationPriority)m.Priority, (MessageStatus)m.Status, m.Attempts, m.NextAttemptAt, m.ProviderMessageId, m.Error, m.AlarmId, m.CreatedAt, m.UpdatedAt);

    private Error? Validate(NotificationRequest? request)
    {
        if (request is null || !request.Kind.IsValid || request.Recipients is null || request.Context is null
            || request.Model.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
        {
            return Invalid(request is null || !request.Kind.IsValid ? "/kind" : request.Recipients is null ? "/recipients" : request.Context is null ? "/context" : "/model");
        }

        if (request.DeduplicationKey is { Length: > 200 })
        {
            return Invalid("/deduplicationKey");
        }

        for (var i = 0; i < request.Recipients.Count; i++)
        {
            if (request.Recipients[i] is not RecipientRef.Address address)
            {
                continue;
            }

            var valid = address.Channel switch
            {
                ChannelKind.Email => EmailRegex().IsMatch(address.Value),
                ChannelKind.Sms => ChannelValidator.PhoneRegex().IsMatch(address.Value),
                ChannelKind.Webhook => address.Value.Length is > 0 and <= 64,
                _ => false,
            };
            // One wrong address in an alarm rule must not keep the message from the other recipients: its own message fails, visibly.
            if (!valid && !(request.Kind.IsAlarm && request.Context.Issuer.Configured))
            {
                return Error.Validation(NotificationErrors.AddressInvalid,
                    [FieldError.Create($"/recipients/{i}/value", ErrorCode.FromTrusted(NotificationErrors.AddressInvalid))]);
            }

            // Ad-hoc addresses: configured recipients (rules, maintenance, reports) or callers allowed to edit notifications.
            if (!request.Context.Issuer.Configured
                && (request.Context.Issuer.User is not { } user || !rights.HasPermission(user, PermissionCode.FromTrusted(EditPermission), time.GetUtcNow())))
            {
                return Error.Forbidden(NotificationErrors.AddressForbidden, ("permission", EditPermission));
            }
        }

        return null;
    }

    private static Error Invalid(string pointer) =>
        Error.Validation(NotificationErrors.RequestInvalid, [FieldError.Create(pointer, ErrorCode.FromTrusted(NotificationErrors.RequestInvalid))]);

    /// <summary>
    /// The maintenance policy (spec NOT §4 step 2): <c>Suppress</c> lets only <c>maintenance.*</c> and <c>system.*</c> through;
    /// <c>CriticalOnly</c> lets alarm kinds through only when Critical.
    /// </summary>
    internal static bool Blocked(NotificationRequest request, MaintenanceNotificationMode mode) => mode switch
    {
        MaintenanceNotificationMode.Suppress => !request.Kind.PassesMaintenance,
        MaintenanceNotificationMode.CriticalOnly => request.Kind.IsAlarm && request.Priority != NotificationPriority.Critical,
        _ => false,
    };

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailRegex();
}
