using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Contacts;
using Watchpoint.Notifications.Internal.Configuration;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Rosters;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Contacts;

/// <summary>
/// External contacts (spec NOT §5): validated CRUD (quick edit) with optimistic versions; audit records name the contact but never carry its
/// personal fields (name, e-mail, phone, notes); privacy erasure deletes the contact and blanks its addresses and bodies in the history.
/// </summary>
internal sealed class ContactService(NotificationConfigStore store, OutboxStore outbox, IAuditSink audit, TimeProvider time)
    : IExternalContacts
{
    public async Task<IReadOnlyList<ExternalContact>> ListAsync(CancellationToken ct) =>
        [.. (await store.GetAsync(ct).ConfigureAwait(false)).Contacts.Values.OrderBy(c => c.Name, StringComparer.CurrentCulture)];

    public async Task<Result<ExternalContact>> GetAsync(ContactId id, CancellationToken ct) =>
        (await store.GetAsync(ct).ConfigureAwait(false)).Contacts.TryGetValue(id, out var contact)
            ? contact
            : Error.NotFound(NotificationErrors.ContactNotFound, ("id", id.Value));

    public async Task<Result<ExternalContact>> SaveAsync(ContactId id, ContactDocument document, long? expectedVersion, UserId actor, CancellationToken ct)
    {
        if (Validate(document) is { Count: > 0 } problems)
        {
            return Error.Validation(NotificationErrors.ContactInvalid, [.. problems.Select(p => FieldError.Create(p.Path, ErrorCode.FromTrusted(p.Code), ("reason", p.Reason)))]);
        }

        if (!(await store.SaveContactAsync(id, document, expectedVersion, ct).ConfigureAwait(false)).TryGetValue(out var version, out var refused))
        {
            return refused;
        }

        await AuditAsync(version > 1 ? "notifications.contact.updated" : "notifications.contact.created", id, actor, ct).ConfigureAwait(false);
        return await GetAsync(id, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes a contact that no roster names: whoever is on duty must not vanish from a roster unnoticed.</summary>
    public async Task<Result> DeleteAsync(ContactId id, UserId actor, CancellationToken ct)
    {
        // Checked with the write: another node may put them into a roster at the same moment.
        var deleted = await store.DeleteContactAsync(id, stored => RosterService.Naming(stored, id, []) is { Count: > 0 } rosters
            ? Error.Conflict(NotificationErrors.ContactInUse, ("id", id.Value), ("reason", string.Join(", ", rosters)))
            : null, ct).ConfigureAwait(false);
        if (!deleted.IsSuccess)
        {
            return deleted;
        }

        await AuditAsync("notifications.contact.deleted", id, actor, ct).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>Privacy erasure (HIS §12), also of a contact that a roster names (health then says whose fallback is gone): deletes the contact and removes its personal data from the message history.</summary>
    /// <returns>The number of history messages pseudonymised, or why the contact could not be deleted (then nothing is erased).</returns>
    public async Task<Result<int>> EraseAsync(ContactId id, UserId actor, CancellationToken ct)
    {
        // A contact that is gone already may still have its data in the history.
        var deleted = await store.DeleteContactAsync(id, ct).ConfigureAwait(false);
        if (!deleted.IsSuccess && deleted.Error.Kind != ErrorKind.NotFound)
        {
            return deleted.Error;
        }

        var erased = await outbox.EraseRecipientAsync(id.Value, time.GetUtcNow(), ct).ConfigureAwait(false);
        await AuditAsync("notifications.contact.erased", id, actor, ct).ConfigureAwait(false);
        return erased;
    }

    public static IReadOnlyList<DocumentProblem> Validate(ContactDocument? document)
    {
        var problems = new List<DocumentProblem>();
        if (document is null || string.IsNullOrWhiteSpace(document.Name) || document.Name.Length > 200)
        {
            problems.Add(new("/name", NotificationErrors.ContactInvalid, "missing"));
            return problems;
        }

        if (document.Email is { } email && !ChannelValidator.EmailRegex().IsMatch(email))
        {
            problems.Add(new("/email", NotificationErrors.AddressInvalid, "email"));
        }

        if (document.Phone is { } phone && !ChannelValidator.PhoneRegex().IsMatch(phone))
        {
            problems.Add(new("/phone", NotificationErrors.AddressInvalid, "e164"));
        }

        if (document.Email is null && document.Phone is null)
        {
            problems.Add(new("/email", NotificationErrors.ContactInvalid, "no_address"));
        }

        if (document.TimeZone is { } zone && NodaTime.DateTimeZoneProviders.Tzdb.GetZoneOrNull(zone) is null)
        {
            problems.Add(new("/timeZone", NotificationErrors.ContactInvalid, "time_zone"));
        }

        return problems;
    }

    private async Task AuditAsync(string action, ContactId id, UserId actor, CancellationToken ct) =>
        await audit.WriteAsync(new AuditRecord(new AuditAction(action), AuditOutcome.Success, AuditActor.User(actor.Value, actor.Value.ToString()),
            [new AuditObjectRef("notifications.contact", id.Value)], null,
            NotificationsJson.Element(new System.Text.Json.Nodes.JsonObject
            {
                ["redacted"] = new System.Text.Json.Nodes.JsonArray([.. ContactDocument.PersonalFields.Select(f => (System.Text.Json.Nodes.JsonNode?)f)]),
            })), ct).ConfigureAwait(false);
}
