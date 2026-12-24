using Watchpoint.Kernel.Ids;

namespace Watchpoint.Identity.Contracts;

/// <summary>
/// Display names for the answers that carry a record with a user in it, e.g. who acknowledged an alarm (spec IDN §4). Whoever may read
/// the record may read the name; an answer never takes ids from the client to look them up here.
/// </summary>
public interface IUserNames
{
    /// <summary>The display name of a user now, from memory: no database access, also for a user that does not exist.</summary>
    /// <param name="id">The user.</param>
    /// <returns>The name, or <see langword="null"/> for no user, an unknown one or a deleted one.</returns>
    string? NameOf(UserId? id);
}
