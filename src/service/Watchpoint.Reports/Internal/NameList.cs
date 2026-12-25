using System.Globalization;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Reports.Internal;

/// <summary>Lists of names to choose from: by a part of the name, in pages.</summary>
internal static class NameList
{
    /// <summary>The most ids asked for at once.</summary>
    public const int MaxIds = 100;

    /// <summary>A page of the items by name.</summary>
    /// <param name="all">All of them.</param>
    /// <param name="idOf">The id of one.</param>
    /// <param name="nameOf">Its name.</param>
    /// <param name="text">A part of the name.</param>
    /// <param name="ids">Only these, to name what was chosen; none for all.</param>
    /// <param name="page">The page.</param>
    public static Result<Page<T>> PageOf<T>(IEnumerable<T> all, Func<T, Guid> idOf, Func<T, string> nameOf, string? text, IReadOnlyCollection<Guid> ids, PageRequest page)
    {
        var wanted = text?.Trim();
        var found = all.Where(r => (ids.Count == 0 || ids.Contains(idOf(r))) && (string.IsNullOrEmpty(wanted) || Contains(nameOf(r), wanted)))
            .OrderBy(nameOf, StringComparer.OrdinalIgnoreCase).ThenBy(idOf).ToList();
        var start = 0;
        if (page.Cursor is { } cursor)
        {
            start = Guid.TryParseExact(cursor, "N", out var last) ? found.FindIndex(r => idOf(r) == last) + 1 : 0;
            if (start == 0)
            {
                return CommonErrors.CursorInvalid();
            }
        }

        var items = found.Skip(start).Take(page.Limit).ToList();
        return new Page<T>(items, start + items.Count < found.Count ? idOf(items[^1]).ToString("N") : null);
    }

    /// <summary>The persons among the users.</summary>
    /// <param name="users">The users.</param>
    /// <param name="enabled">Only the enabled ones; <see langword="null"/> for all.</param>
    public static IEnumerable<User> PersonsOf(IUserDirectory users, bool? enabled)
    {
        string? cursor = null;
        do
        {
            var page = users.Query(new UserQuery(Kind: UserKind.Person, Enabled: enabled), new PageRequest(PageRequest.MaxLimit, cursor));
            foreach (var user in page.Items)
            {
                yield return user;
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }

    private static bool Contains(string name, string text) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(name, text, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
}
