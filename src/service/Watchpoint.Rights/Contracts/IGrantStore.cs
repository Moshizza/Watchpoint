using Watchpoint.Kernel.Ids;

namespace Watchpoint.Rights.Contracts;

/// <summary>The grants of every user, held in memory and persisted (spec RGT §5, §11).</summary>
public interface IGrantStore
{
    /// <summary>Gets the grants of a user (empty when none). In memory.</summary>
    /// <param name="user">The user.</param>
    /// <returns>The grants.</returns>
    IReadOnlyList<RightGrant> GetGrants(UserId user);

    /// <summary>The users who hold grants.</summary>
    /// <returns>The users.</returns>
    IReadOnlyCollection<UserId> GetUsers();

    /// <summary>Replaces all grants of a user and persists them.</summary>
    /// <param name="user">The user.</param>
    /// <param name="grants">The new grants (already validated).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    Task ReplaceAsync(UserId user, IReadOnlyList<RightGrant> grants, CancellationToken ct);

    /// <summary>
    /// Replaces all grants of a user with grants calculated from what this node knows, unless another node changed that meanwhile
    /// (spec RGT §11.1): then nothing is written, the node knows the change, and the caller calculates again.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="grants">The new grants (already validated).</param>
    /// <param name="basedOn">The grants the new ones were calculated from, by user.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="false"/> when one of <paramref name="basedOn"/> is no longer what is stored.</returns>
    Task<bool> TryReplaceAsync(UserId user, IReadOnlyList<RightGrant> grants, IReadOnlyDictionary<UserId, IReadOnlyList<RightGrant>> basedOn, CancellationToken ct);

    /// <summary>Raised after the grants of some users changed.</summary>
    event EventHandler<GrantsChangedEventArgs>? Changed;
}

/// <summary>The users whose grants changed.</summary>
public sealed class GrantsChangedEventArgs(IReadOnlyCollection<UserId> users) : EventArgs
{
    /// <summary>Gets the users.</summary>
    public IReadOnlyCollection<UserId> Users { get; } = users;
}
