using System.Data.Common;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Contracts;

/// <summary>One change of the users and identity providers in a publish (spec IDN §4.1, CFG §4). An expected version of <see langword="null"/> creates the object.</summary>
public abstract record IdentityChange
{
    /// <summary>
    /// Creates a user (or brings a deleted one back under the same id), or replaces every field of a user that <see cref="NewUser"/> names. A new
    /// or restored local account has no password. <see cref="NewUser.MustChangePassword"/> is not configuration and is ignored.
    /// </summary>
    /// <param name="Id">The user.</param>
    /// <param name="User">The account.</param>
    /// <param name="ExpectedVersion">The version (<see cref="IIdentityConfiguration.VersionOf"/>) the editor read.</param>
    public sealed record SaveUser(UserId Id, NewUser User, long? ExpectedVersion) : IdentityChange;

    /// <summary>Deletes a user.</summary>
    /// <param name="Id">The user.</param>
    /// <param name="ExpectedVersion">The version the editor read.</param>
    public sealed record DeleteUser(UserId Id, long? ExpectedVersion) : IdentityChange;

    /// <summary>Creates or replaces a provider. Its secret keeps its value unless a new one comes with it, and goes when the settings use none.</summary>
    /// <param name="Id">The provider.</param>
    /// <param name="Provider">The settings.</param>
    /// <param name="NewSecret">Whether a new secret comes with the change (never its value: see <see cref="IIdentityConfiguration.PrepareAsync"/>).</param>
    /// <param name="ExpectedVersion">The version the editor read.</param>
    public sealed record SaveProvider(Guid Id, IdentityProviderDraft Provider, bool NewSecret, long? ExpectedVersion) : IdentityChange;

    /// <summary>Deletes a provider with its secret and account links.</summary>
    /// <param name="Id">The provider.</param>
    /// <param name="ExpectedVersion">The version the editor read.</param>
    public sealed record DeleteProvider(Guid Id, long? ExpectedVersion) : IdentityChange;
}

/// <summary>A rule a change breaks, or a consequence the publisher should know (spec IDN §4.1).</summary>
/// <param name="Change">The change, or <see langword="null"/> when only all of them together break the rule.</param>
/// <param name="Path">The JSON pointer of the field, if any.</param>
/// <param name="Error">What is wrong: code and arguments.</param>
/// <param name="Warning">Whether it only warns.</param>
public sealed record IdentityFinding(IdentityChange? Change, string? Path, Error Error, bool Warning = false);

/// <summary>Identity changes written in a caller's transaction, not in force yet.</summary>
public interface IPreparedIdentityBatch
{
    /// <summary>Gets the users created or changed, as they are after the commit.</summary>
    IReadOnlyDictionary<UserId, User> Users { get; }

    /// <summary>Gets the providers created or changed, as they are after the commit.</summary>
    IReadOnlyDictionary<Guid, IdentityProvider> Providers { get; }

    /// <summary>After the commit: puts the changes in force, ends the sessions of disabled, demoted and deleted users and lets other writes go.</summary>
    /// <returns>A task.</returns>
    Task CompleteAsync();

    /// <summary>The transaction was rolled back: forgets the changes and lets other writes go.</summary>
    /// <returns>A task.</returns>
    Task AbortAsync();
}

/// <summary>
/// The users and identity providers as published configuration (spec IDN §4.1, CFG §7.1). The rules U1–U9 are checked for the publishing user
/// on the accounts as they are after <em>all</em> the changes, so that two changes cannot do together what one may not.
/// </summary>
public interface IIdentityConfiguration
{
    /// <summary>Lists every user that is not deleted (no limit, unlike <see cref="IUserDirectory.Query"/>).</summary>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The users.</returns>
    Task<IReadOnlyList<User>> ListUsersAsync(CancellationToken ct);

    /// <summary>Finds a user that is not deleted.</summary>
    /// <param name="id">The user.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The user, or <see langword="null"/>.</returns>
    Task<User?> FindUserAsync(UserId id, CancellationToken ct);

    /// <summary>
    /// The version of the configured fields of a user: a hash of them. <see cref="User.Version"/> also changes with each sign-in and password
    /// change, which must neither outdate a draft nor stop a rollback.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <returns>The version, at least 1.</returns>
    long VersionOf(User user);

    /// <summary>Checks changes without writing them.</summary>
    /// <param name="changes">The changes.</param>
    /// <param name="actor">Who would publish them; <see langword="null"/> is the system.</param>
    /// <param name="ct">Cancels the check.</param>
    /// <returns>What is wrong with them, and what to know.</returns>
    Task<IReadOnlyList<IdentityFinding>> CheckAsync(IReadOnlyList<IdentityChange> changes, UserId? actor, CancellationToken ct);

    /// <summary>
    /// Checks the changes again and writes them through <paramref name="connection"/> in <paramref name="transaction"/>, without committing.
    /// Other writes of users wait until the batch is completed or aborted.
    /// </summary>
    /// <param name="changes">The changes.</param>
    /// <param name="context">Who and why (origin <c>publish:&lt;changeSetId&gt;</c>).</param>
    /// <param name="readSecret">Reads the new secret of a provider (<see cref="IdentityChange.SaveProvider.NewSecret"/>).</param>
    /// <param name="connection">The open connection of the configuration database.</param>
    /// <param name="transaction">The caller's transaction on it.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The prepared batch, or the first rule broken (nothing stays written).</returns>
    Task<Result<IPreparedIdentityBatch>> PrepareAsync(IReadOnlyList<IdentityChange> changes, ChangeContext context, Func<Guid, CancellationToken, Task<Result<string>>> readSecret,
        DbConnection connection, DbTransaction transaction, CancellationToken ct);

    /// <summary>Reads the users again from the database (another node published, or completing failed) and ends the sessions of those who can no longer have one.</summary>
    /// <param name="users">The changed users.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A task.</returns>
    Task ReloadAsync(IReadOnlyList<UserId> users, CancellationToken ct);
}
