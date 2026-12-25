using System.Globalization;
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
    /// <summary>The most ids asked for at once.</summary>
    public const int MaxIds = 100;

    /// <summary>The enabled persons and the contacts by name.</summary>
    /// <param name="text">A part of the name.</param>
    /// <param name="ids">Only these, to name those of a schedule.</param>
    /// <param name="page">The page.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<Result<Page<ScheduleRecipient>>> ListAsync(string? text, IReadOnlyCollection<Guid> ids, PageRequest page, CancellationToken ct)
    {
        List<ScheduleRecipient> all = [.. Persons(), .. (contacts is null ? [] : await contacts.ListAsync(ct).ConfigureAwait(false)).Select(c => new ScheduleRecipient("contact", c.Id.Value, c.Name, c.Email is not null))];
        var wanted = text?.Trim();
        var found = all.Where(r => (ids.Count == 0 || ids.Contains(r.Id)) && (string.IsNullOrEmpty(wanted) || Contains(r.Name, wanted)))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Id).ToList();
        var start = 0;
        if (page.Cursor is { } cursor)
        {
            start = Guid.TryParseExact(cursor, "N", out var last) ? found.FindIndex(r => r.Id == last) + 1 : 0;
            if (start == 0)
            {
                return CommonErrors.CursorInvalid();
            }
        }

        var items = found.Skip(start).Take(page.Limit).ToList();
        return new Page<ScheduleRecipient>(items, start + items.Count < found.Count ? items[^1].Id.ToString("N") : null);
    }

    private static bool Contains(string name, string text) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(name, text, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    private IEnumerable<ScheduleRecipient> Persons()
    {
        var now = time.GetUtcNow();
        string? cursor = null;
        do
        {
            var page = users.Query(new UserQuery(Kind: UserKind.Person, Enabled: true), new PageRequest(PageRequest.MaxLimit, cursor));
            foreach (var user in page.Items.Where(u => !(u.ValidUntil <= now)))
            {
                yield return new ScheduleRecipient("user", user.Id.Value, user.DisplayName, null);
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }
}
