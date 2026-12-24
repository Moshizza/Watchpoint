using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Storage;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Rights.Internal.Configuration;

/// <summary>
/// The calendars that schedule grants (SCH §7). A user's grants are one object, named by the user. The grants an account left behind when it
/// was deleted do not count: nobody could change them.
/// </summary>
/// <param name="store">The grants.</param>
/// <param name="users">The users.</param>
/// <param name="usage">The guard against a calendar that is deleted meanwhile; <see langword="null"/> without scheduling.</param>
internal sealed class GrantCalendars(GrantStore store, ICopyDirectory users, ICalendarUsage? usage) : ICalendarReferenceProvider
{
    private const string View = "config.rights.view";

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<CalendarReference>> GetReferencesAsync(CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<CalendarReference>>([.. store.All().SelectMany(g => users.Find(g.User) is { } user ? Of(g.User, user.DisplayName, g.Grants) : [])]);

    /// <inheritdoc />
    public IReadOnlyList<CalendarReference> ReferencesIn(DraftEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var user = UserId.From(entry.Ref.Id);
        return entry.Ref.Type == GrantsObjectType.TypeName && entry.Content is { } content && GrantsObjectType.TryParse(content, user, out var grants, out _)
            ? Of(user, users.Find(user)?.DisplayName ?? user.ToString(), grants)
            : [];
    }

    /// <summary>Announces that grants are being saved: their calendars are not deleted until the lease is disposed.</summary>
    /// <param name="grants">The grants.</param>
    /// <param name="draft">The entries of the publish; empty for a direct change.</param>
    /// <param name="kind">The kind of the refusal.</param>
    /// <returns>The lease, or <c>rights.grant.calendar_unknown</c>.</returns>
    public Result<IDisposable> Use(IEnumerable<RightGrant> grants, IReadOnlyCollection<DraftEntry> draft, ErrorKind kind)
    {
        ArgumentNullException.ThrowIfNull(grants);
        var keys = Keys(grants);
        if (keys.Count == 0 || usage is null)
        {
            return new NoLease();
        }

        return usage.Begin(keys, draft).TryGetValue(out var lease, out var gone)
            ? Result.Success(lease)
            : RightsErrors.CalendarUnknown(kind, gone.Args.GetValueOrDefault("calendar") as string ?? keys[0]);
    }

    private static List<CalendarReference> Of(UserId user, string name, IReadOnlyList<RightGrant> grants) =>
        [.. Keys(grants).Select(k => new CalendarReference(k, GrantsObjectType.TypeName, user.Value, name, View))];

    private static List<string> Keys(IEnumerable<RightGrant> grants) => [.. grants.Select(g => g.ScheduleCalendar).OfType<string>().Distinct(StringComparer.Ordinal)];

    private sealed class NoLease : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
