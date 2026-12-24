using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Testing.Identity;

/// <summary>Display names of the given users; anybody else is unknown.</summary>
internal sealed class FakeUserNames(params (UserId Id, string Name)[] users) : IUserNames
{
    private readonly Dictionary<UserId, string> _users = users.ToDictionary(u => u.Id, u => u.Name);

    public string? NameOf(UserId? id) => id is { } user ? _users.GetValueOrDefault(user) : null;

    /// <summary>Renames a user, or deletes them (<see langword="null"/>).</summary>
    public void Set(UserId id, string? name)
    {
        _users.Remove(id);
        if (name is not null)
        {
            _users[id] = name;
        }
    }
}
