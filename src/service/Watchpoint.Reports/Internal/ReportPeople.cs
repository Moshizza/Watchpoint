using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Reports.Internal;

/// <summary>Somebody whose work a report can show.</summary>
/// <param name="Id">The user or the group.</param>
/// <param name="Name">The name.</param>
internal sealed record ReportPerson(Guid Id, string Name);

/// <summary>
/// The users and groups to choose for a report about persons (spec RPT §9): names only. A person who is disabled now is there as well, because the
/// report is about the past.
/// </summary>
internal sealed class ReportPeople(IUserDirectory users, IUserGroupService? groups = null)
{
    /// <summary>The persons by name.</summary>
    /// <param name="text">A part of the name.</param>
    /// <param name="ids">Only these, to name what was chosen.</param>
    /// <param name="page">The page.</param>
    public Result<Page<ReportPerson>> Users(string? text, IReadOnlyCollection<Guid> ids, PageRequest page) =>
        NameList.PageOf(NameList.PersonsOf(users, enabled: null).Select(u => new ReportPerson(u.Id.Value, u.DisplayName)), p => p.Id, p => p.Name, text, ids, page);

    /// <summary>The groups by name.</summary>
    /// <param name="culture">The language of the names.</param>
    /// <param name="text">A part of the name.</param>
    /// <param name="ids">Only these, to name what was chosen.</param>
    /// <param name="page">The page.</param>
    public Result<Page<ReportPerson>> Groups(string culture, string? text, IReadOnlyCollection<Guid> ids, PageRequest page) =>
        NameList.PageOf((groups?.List() ?? []).Select(g => new ReportPerson(g.Id.Value, g.Name.Resolve(culture))), p => p.Id, p => p.Name, text, ids, page);
}
