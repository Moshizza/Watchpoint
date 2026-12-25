using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts.Contacts;

namespace Watchpoint.Reports.Internal.Schedules;

/// <summary>Somebody a schedule can be for.</summary>
/// <param name="Kind"><c>user</c> or <c>contact</c>.</param>
/// <param name="Id">The user or the external contact.</param>
/// <param name="Name">The name.</param>
/// <param name="HasEmail">Whether the contact has an e-mail address; not said of users.</param>
internal sealed record ScheduleRecipient(string Kind, Guid Id, string Name, bool? HasEmail);

/// <summary>The people to choose for a schedule (spec RPT §9): names only, never an address, neither shown nor searched.</summary>
internal sealed class ScheduleRecipients(IUserDirectory users, TimeProvider time, IExternalContacts? contacts = null)
{
    /// <summary>The enabled persons and the contacts by name.</summary>
    /// <param name="text">A part of the name.</param>
    /// <param name="ids">Only these, to name those of a schedule.</param>
    /// <param name="page">The page.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<Result<Page<ScheduleRecipient>>> ListAsync(string? text, IReadOnlyCollection<Guid> ids, PageRequest page, CancellationToken ct)
    {
        List<ScheduleRecipient> all = [.. Persons(), .. (contacts is null ? [] : await contacts.ListAsync(ct).ConfigureAwait(false)).Select(c => new ScheduleRecipient("contact", c.Id.Value, c.Name, c.Email is not null))];
        return NameList.PageOf(all, r => r.Id, r => r.Name, text, ids, page);
    }

    private IEnumerable<ScheduleRecipient> Persons()
    {
        var now = time.GetUtcNow();
        return NameList.PersonsOf(users, enabled: true).Where(u => !(u.ValidUntil <= now)).Select(u => new ScheduleRecipient("user", u.Id.Value, u.DisplayName, null));
    }
}
