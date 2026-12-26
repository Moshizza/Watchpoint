using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Rosters;
using Watchpoint.Notifications.Internal.Adapters;
using Watchpoint.Notifications.Internal.Configuration;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Notifications.Internal.Rosters;

/// <summary>
/// On-call rosters (spec NOT §10): validated CRUD, who is on duty, and the rosters whose fallback reaches nobody any more. A roster is only stored
/// with a fallback that has an address that can be used: it is the last one who can still hear of an alarm.
/// </summary>
/// <param name="store">The stored configuration.</param>
/// <param name="duty">Who is on duty.</param>
/// <param name="recipients">Expands recipients.</param>
/// <param name="verified">The verified addresses.</param>
/// <param name="users">The users.</param>
/// <param name="audit">The audit.</param>
/// <param name="time">The clock.</param>
/// <param name="calendars">Keeps a calendar from going while a roster starts to use it; <see langword="null"/> without scheduling.</param>
/// <param name="alarms">What the alarm rules send; <see langword="null"/> without alarms.</param>
internal sealed class RosterService(NotificationConfigStore store, RosterDuty duty, RecipientResolver recipients, VerifiedAddresses verified, IUserDirectory users, IAuditSink audit,
    TimeProvider time, ICalendarUsage? calendars = null, IAlarmNotifyActions? alarms = null) : ICalendarReferenceProvider, IRosterStatus
{
    /// <summary>The most days of a plan: two months, as a calendar has them.</summary>
    public const int MaxPlanDays = 62;

    private const int MaxEntries = 500;
    private const int MaxRecipients = 50;

    public async Task<IReadOnlyList<StoredRoster>> ListAsync(CancellationToken ct) =>
        [.. (await store.GetAsync(ct).ConfigureAwait(false)).Rosters.Values.OrderBy(r => r.Document.Name, StringComparer.CurrentCulture)];

    public async Task<Result<StoredRoster>> GetAsync(RosterId id, CancellationToken ct) =>
        (await store.GetAsync(ct).ConfigureAwait(false)).Rosters.TryGetValue(id, out var roster) ? roster : NotFound(id);

    public async Task<Result<StoredRoster>> SaveAsync(RosterId id, RosterDocument? document, long? expectedVersion, UserId actor, CancellationToken ct)
    {
        if (await ValidateAsync(document, null, ct).ConfigureAwait(false) is { Count: > 0 } problems)
        {
            return Error.Validation(NotificationErrors.RosterInvalid, [.. problems.Select(p => FieldError.Create(p.Path, ErrorCode.FromTrusted(p.Code), ("reason", p.Reason)))]);
        }

        IDisposable? lease = null;
        if (calendars is not null && !calendars.Begin(CalendarsOf(document!), []).TryGetValue(out lease, out var gone))
        {
            return gone;
        }

        using (lease)
        {
            StoredRoster? existing = null;
            var saved = await store.SaveRosterAsync(id, document!, expectedVersion, stored =>
            {
                existing = stored.Rosters.GetValueOrDefault(id);

                // Checked again with the write: another node may have deleted somebody meanwhile.
                return ContactsOf(document!).FirstOrDefault(c => !stored.Contacts.ContainsKey(new ContactId(c))) is var gone && gone != default
                    ? Error.Conflict(NotificationErrors.ContactNotFound, ("id", gone))
                    : null;
            }, ct).ConfigureAwait(false);
            if (!saved.IsSuccess)
            {
                return saved.Error;
            }

            await AuditAsync(existing is null ? "notifications.roster.created" : "notifications.roster.updated", id, existing?.Document, document, actor, ct).ConfigureAwait(false);
        }

        return await GetAsync(id, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes a roster that no alarm rule names: its alarms would reach nobody.</summary>
    public async Task<Result> DeleteAsync(RosterId id, UserId actor, CancellationToken ct)
    {
        if (RulesNaming(id, []) is { Count: > 0 } rules)
        {
            return Error.Conflict(NotificationErrors.RosterInUse, ("id", id.Value), ("reason", string.Join(", ", rules)));
        }

        var existing = (await store.GetAsync(ct).ConfigureAwait(false)).Rosters.GetValueOrDefault(id);
        var deleted = await store.DeleteRosterAsync(id, ct).ConfigureAwait(false);
        if (!deleted.IsSuccess)
        {
            return deleted;
        }

        await AuditAsync("notifications.roster.deleted", id, existing?.Document, null, actor, ct).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>Who is told at an instant (the API of the user interface).</summary>
    public async Task<Result<OnDutyDto>> OnDutyAsync(RosterId id, DateTimeOffset? at, CancellationToken ct)
    {
        var instant = at ?? time.GetUtcNow();
        var snapshot = await store.GetAsync(ct).ConfigureAwait(false);
        if (!snapshot.Rosters.TryGetValue(id, out var roster))
        {
            return NotFound(id);
        }

        var now = duty.At(roster.Document, instant);
        var onDuty = await PersonsAsync(now.OnDuty, snapshot, ct).ConfigureAwait(false);
        var fallback = await PersonsAsync(now.Fallback, snapshot, ct).ConfigureAwait(false);
        return new OnDutyDto(instant, onDuty, fallback, !onDuty.Any(p => p.Reachable));
    }

    /// <summary>Who is told on some days, in the time zone of the roster, with the gaps in which only the fallback is left.</summary>
    /// <param name="id">The roster.</param>
    /// <param name="from">The first day.</param>
    /// <param name="to">The last day, at most <see cref="MaxPlanDays"/> days in all.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The plan.</returns>
    public async Task<Result<DutyPlanDto>> PlanAsync(RosterId id, DateOnly from, DateOnly to, CancellationToken ct)
    {
        // A day more on each side must exist, too: a night goes on into the next day.
        if (to < from || to.DayNumber - from.DayNumber >= MaxPlanDays || from.Year < 1970 || to.Year > 9000)
        {
            return Error.Validation(NotificationErrors.RosterInvalid, [FieldError.Create("/to", ErrorCode.FromTrusted(NotificationErrors.RosterInvalid), ("reason", to < from ? "before_from" : "too_many"))]);
        }

        var snapshot = await store.GetAsync(ct).ConfigureAwait(false);
        if (!snapshot.Rosters.TryGetValue(id, out var roster))
        {
            return NotFound(id);
        }

        var (zone, days) = duty.Plan(roster.Document, from, to);
        Dictionary<RecipientRef, IReadOnlyList<OnDutyPersonDto>> persons = [];
        foreach (var who in days.SelectMany(d => d.Spans).SelectMany(s => s.OnDuty).Distinct())
        {
            persons[who] = await PersonsAsync([who], snapshot, ct).ConfigureAwait(false);
        }

        var fallback = await PersonsAsync([.. (roster.Document.Fallback ?? []).Select(f => f.ToRef()).OfType<RecipientRef>()], snapshot, ct).ConfigureAwait(false);
        return new DutyPlanDto(zone, fallback, [.. days.Select(d => new DutyDayDto(d.Date, [.. d.Spans.Select(s =>
        {
            List<OnDutyPersonDto> onDuty = [.. s.OnDuty.SelectMany(r => persons[r])];
            return new DutySpanDto(s.From, s.To, onDuty, !onDuty.Any(p => p.Reachable));
        })]))]);
    }

    /// <summary>The rosters whose fallback has no address that can be used any more (a user disabled, an address changed, a contact erased).</summary>
    /// <returns>Their names.</returns>
    public async Task<IReadOnlyList<string>> WithoutFallbackAsync(CancellationToken ct)
    {
        var snapshot = await store.GetAsync(ct).ConfigureAwait(false);
        List<string> found = [];
        foreach (var roster in snapshot.Rosters.Values)
        {
            if (!await ReachesAsync([.. (roster.Document.Fallback ?? []).Select(f => f.ToRef()).OfType<RecipientRef>()], snapshot, ct).ConfigureAwait(false))
            {
                found.Add(roster.Document.Name);
            }
        }

        return [.. found.Order(StringComparer.Ordinal)];
    }

    /// <summary>The names of the alarm rules that send to a roster.</summary>
    /// <param name="roster">The roster.</param>
    /// <param name="draft">The entries published with the change, which may delete or change the rules.</param>
    /// <returns>The names.</returns>
    public IReadOnlyList<string> RulesNaming(RosterId roster, IReadOnlyCollection<DraftEntry> draft) =>
        [.. (alarms?.List(draft) ?? []).Where(a => AlarmNotificationHook.ParseRecipients(a.Parameters).Any(r => r is RecipientRef.Roster named && named.Id == roster))
            .Select(a => a.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>The names of the rosters that name a contact.</summary>
    /// <param name="contact">The contact.</param>
    /// <param name="draft">The entries published with the change, which may delete or change the rosters.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The names; none when the contact can go.</returns>
    public async Task<IReadOnlyList<string>> NamingAsync(ContactId contact, IReadOnlyCollection<DraftEntry> draft, CancellationToken ct) =>
        Naming(await store.GetAsync(ct).ConfigureAwait(false), contact, draft);

    /// <inheritdoc cref="NamingAsync"/>
    public static IReadOnlyList<string> Naming(Snapshot snapshot, ContactId contact, IReadOnlyCollection<DraftEntry> draft)
    {
        var changed = draft.Where(e => e.Ref.Type == NotificationObjectType.RosterType).ToList();
        var live = snapshot.Rosters.Values.Where(r => changed.All(c => c.Ref.Id != r.Id.Value)).Select(r => r.Document);
        return [.. live.Concat(changed.Where(c => c.Operation != EntryOperation.Delete && c.Content is not null).Select(c => NotificationsJson.Deserialize<RosterDocument>(c.Content!.Value)!))
            .Where(r => ContactsOf(r).Contains(contact.Value)).Select(r => r.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    private static IEnumerable<Guid> ContactsOf(RosterDocument roster) =>
        (roster.Fallback ?? []).Concat((roster.Entries ?? []).SelectMany(e => e.Recipients ?? [])).Select(r => r.Contact).OfType<Guid>();

    /// <summary>The problems of a document.</summary>
    /// <param name="document">The document.</param>
    /// <param name="draft">The entries published with it, which may create the calendars and contacts it names; <see langword="null"/> for a direct change.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The problems.</returns>
    public async Task<IReadOnlyList<DocumentProblem>> ValidateAsync(RosterDocument? document, IReadOnlyCollection<DraftEntry>? draft, CancellationToken ct)
    {
        if (document is null || string.IsNullOrWhiteSpace(document.Name) || document.Name.Length > 200)
        {
            return [new("/name", NotificationErrors.RosterInvalid, "missing")];
        }

        var problems = new List<DocumentProblem>();
        void Add(string path, string reason) => problems.Add(new DocumentProblem(path, NotificationErrors.RosterInvalid, reason));
        if (document.TimeZone is { } zone && NodaTime.DateTimeZoneProviders.Tzdb.GetZoneOrNull(zone) is null)
        {
            Add("/timeZone", "time_zone");
        }

        var snapshot = WithDraft(await store.GetAsync(ct).ConfigureAwait(false), draft ?? []);
        if (document.Entries is { Count: > MaxEntries })
        {
            Add("/entries", "too_many");
            return problems;
        }

        for (var i = 0; i < (document.Entries?.Count ?? 0); i++)
        {
            Check(document.Entries![i], $"/entries/{i}", snapshot, draft ?? [], Add);
        }

        var fallback = document.Fallback ?? [];
        for (var i = 0; i < fallback.Count; i++)
        {
            if (fallback[i]?.ToRef() is not { } r || !Known(r, snapshot))
            {
                Add($"/fallback/{i}", "recipient");
            }
        }

        if (fallback.Count is 0 or > MaxRecipients)
        {
            Add("/fallback", fallback.Count == 0 ? "missing" : "too_many");
        }
        else if (problems.Count == 0 && !await ReachesAsync([.. fallback.Select(f => f.ToRef()!)], snapshot, ct).ConfigureAwait(false))
        {
            problems.Add(new DocumentProblem("/fallback", NotificationErrors.RosterInvalid, "no_usable_address"));
        }

        return problems;
    }

    /// <summary>The calendars of a document.</summary>
    public static IReadOnlyList<string> CalendarsOf(RosterDocument document) =>
        [.. (document.Entries ?? []).Select(e => e.Calendar).Where(c => !string.IsNullOrEmpty(c)).OfType<string>().Distinct(StringComparer.Ordinal)];

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<CalendarReference>> GetReferencesAsync(CancellationToken ct) =>
        [.. (await store.GetAsync(ct).ConfigureAwait(false)).Rosters.Values.SelectMany(r => References(r.Id.Value, r.Document))];

    /// <inheritdoc />
    public IReadOnlyList<CalendarReference> ReferencesIn(DraftEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        try
        {
            return entry.Ref.Type == NotificationObjectType.RosterType && entry.Content is { } content && NotificationsJson.Deserialize<RosterDocument>(content) is { } document
                ? [.. References(entry.Ref.Id, document)]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IEnumerable<CalendarReference> References(Guid id, RosterDocument document) =>
        CalendarsOf(document).Select(c => new CalendarReference(c, NotificationObjectType.RosterType, id, document.Name, NotificationObjectType.ViewPermission));

    private static Error NotFound(RosterId id) => Error.NotFound(NotificationErrors.RosterNotFound, ("id", id.Value));

    /// <summary>The contacts as the draft leaves them: a roster may be published together with the contact it names.</summary>
    private static Snapshot WithDraft(Snapshot snapshot, IReadOnlyCollection<DraftEntry> draft)
    {
        var changes = draft.Where(e => e.Ref.Type == NotificationObjectType.ContactType).ToList();
        if (changes.Count == 0)
        {
            return snapshot;
        }

        var contacts = snapshot.Contacts.ToDictionary();
        foreach (var change in changes)
        {
            var id = new ContactId(change.Ref.Id);
            contacts.Remove(id);
            if (change.Operation != EntryOperation.Delete && change.Content is { } content && NotificationsJson.Deserialize<ContactDocument>(content) is { } document)
            {
                contacts[id] = NotificationConfigStore.ToContact(id, document, 0);
            }
        }

        return snapshot with { Contacts = contacts };
    }

    private void Check(RosterEntryDocument? entry, string path, Snapshot snapshot, IReadOnlyCollection<DraftEntry> draft, Action<string, string> add)
    {
        if (entry is null)
        {
            add(path, "missing");
            return;
        }

        if (entry.From > entry.To)
        {
            add(path + "/to", "before_from");
        }

        if (entry.Calendar is { Length: > 0 } calendar && calendars?.Exists(calendar, draft) == false)
        {
            add(path + "/calendar", "calendar");
        }

        for (var i = 0; i < (entry.Ranges?.Count ?? 0); i++)
        {
            if (entry.Ranges![i] is not { Days.Count: > 0 } shift || shift.Days.Any(d => !Enum.IsDefined(d)))
            {
                add($"{path}/ranges/{i}/days", "missing");
            }
        }

        if (entry.Recipients is not { Count: > 0 and <= MaxRecipients } people)
        {
            add(path + "/recipients", entry.Recipients is { Count: > 0 } ? "too_many" : "missing");
            return;
        }

        for (var i = 0; i < people.Count; i++)
        {
            if (people[i]?.ToRef() is not (RecipientRef.User or RecipientRef.Contact) || !Known(people[i].ToRef()!, snapshot))
            {
                add($"{path}/recipients/{i}", "recipient");
            }
        }
    }

    private bool Known(RecipientRef r, Snapshot snapshot) => r switch
    {
        RecipientRef.User u => users.Get(u.Id).IsSuccess,
        RecipientRef.Contact c => snapshot.Contacts.ContainsKey(c.Id),
        RecipientRef.Address a => a.Channel switch
        {
            ChannelKind.Email => ChannelValidator.EmailRegex().IsMatch(a.Value),
            ChannelKind.Sms => ChannelValidator.PhoneRegex().IsMatch(a.Value),
            ChannelKind.Webhook => snapshot.Channels.TryGetValue(a.Value, out var channel) && channel.Document.Kind == ChannelKind.Webhook,
            _ => false,
        },
        _ => true, // A group: its members say whether it reaches anybody.
    };

    private async Task<bool> ReachesAsync(IReadOnlyList<RecipientRef> refs, Snapshot snapshot, CancellationToken ct) =>
        (await PersonsAsync(refs, snapshot, ct).ConfigureAwait(false)).Any(p => p.Reachable);

    private async Task<IReadOnlyList<OnDutyPersonDto>> PersonsAsync(IReadOnlyList<RecipientRef> refs, Snapshot snapshot, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var addresses = await verified.GetAsync(recipients.Users(refs), false, ct).ConfigureAwait(false);
        List<string> skipped = [];
        var resolved = recipients.Resolve(refs, NotificationKind.AlarmRaised, snapshot, addresses, now, (who, _) => skipped.Add(who));
        return
        [
            .. resolved.Select(r => new OnDutyPersonDto(r.Kind, r.Id, r.Label, Enum.GetValues<ChannelKind>()
                .Any(c => c != ChannelKind.Push && r.AddressFor(c) is { } address && MessageFactory.Instance(snapshot, c, address) is not null))),
            .. skipped.Select(s => s.Split(':')).Select(s => new OnDutyPersonDto(s[0], Guid.TryParse(s[^1], out var id) ? id : null, null, false)),
        ];
    }

    private async Task AuditAsync(string action, RosterId id, RosterDocument? before, RosterDocument? after, UserId actor, CancellationToken ct)
    {
        // Ad-hoc addresses are personal data: the audit keeps the ids of users, groups and contacts only.
        static System.Text.Json.Nodes.JsonNode? Of(RosterDocument? d) => d is null ? null : System.Text.Json.Nodes.JsonNode.Parse(NotificationsJson.Serialize(d with
        {
            Fallback = [.. (d.Fallback ?? []).Select(f => f.Address is null ? f : new RecipientDocument(Address: new AddressDocument(f.Address.Channel, "…")))],
        }));
        await audit.WriteAsync(new AuditRecord(new AuditAction(action), AuditOutcome.Success, AuditActor.User(actor.Value, actor.Value.ToString()),
            [new AuditObjectRef(NotificationObjectType.RosterType, id.Value, (after ?? before)?.Name)], null,
            NotificationsJson.Element(new System.Text.Json.Nodes.JsonObject { ["before"] = Of(before), ["after"] = Of(after) })), ct).ConfigureAwait(false);
    }
}

/// <summary>Who a roster reaches at an instant.</summary>
/// <param name="At">The instant.</param>
/// <param name="OnDuty">Who is on duty, in the order of calling.</param>
/// <param name="Fallback">Who is told when none of them can be reached.</param>
/// <param name="UsesFallback">Whether the fallback is told at that instant.</param>
internal sealed record OnDutyDto(DateTimeOffset At, IReadOnlyList<OnDutyPersonDto> OnDuty, IReadOnlyList<OnDutyPersonDto> Fallback, bool UsesFallback);

/// <summary>Who a roster reaches on some days.</summary>
/// <param name="TimeZone">The IANA time zone of the days.</param>
/// <param name="Fallback">Who is told when nobody on duty can be reached.</param>
/// <param name="Days">The days.</param>
internal sealed record DutyPlanDto(string TimeZone, IReadOnlyList<OnDutyPersonDto> Fallback, IReadOnlyList<DutyDayDto> Days);

/// <summary>A day of a plan.</summary>
/// <param name="Date">The day.</param>
/// <param name="Spans">Its spans, without a hole.</param>
internal sealed record DutyDayDto(DateOnly Date, IReadOnlyList<DutySpanDto> Spans);

/// <summary>A time in which the same people are on duty.</summary>
/// <param name="From">The start.</param>
/// <param name="To">The end, exclusive.</param>
/// <param name="OnDuty">Who is on duty, in the order of calling.</param>
/// <param name="UsesFallback">Whether only the fallback can be reached.</param>
internal sealed record DutySpanDto(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<OnDutyPersonDto> OnDuty, bool UsesFallback);

/// <summary>A person or address of a roster.</summary>
/// <param name="Kind"><c>user</c>, <c>contact</c>, <c>address</c> or <c>group</c> (one that does not exist any more).</param>
/// <param name="Id">The id.</param>
/// <param name="Name">The name; <see langword="null"/> for one who gets no messages (disabled or gone).</param>
/// <param name="Reachable">Whether there is an address that can be used, and a channel for it.</param>
internal sealed record OnDutyPersonDto(string Kind, Guid? Id, string? Name, bool Reachable);
