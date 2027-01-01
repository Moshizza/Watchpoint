namespace Watchpoint.Storage.Contracts;

/// <summary>
/// The views for BI tools on one database, and the database role that reads them and nothing else (spec RPT §7.1). A site whose stores are in several
/// databases has one of these for each.
/// </summary>
public interface IBiAccess
{
    /// <summary>Makes the views, and gives them to the role where it exists. Repeatable; it makes no role.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see langword="false"/> while a store has not made its tables yet, or somebody reads views that have to change: try again later.</returns>
    Task<bool> InstallAsync(CancellationToken ct);

    /// <summary>What is there. Changes nothing.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The state.</returns>
    Task<BiAccessState> StateAsync(CancellationToken ct);

    /// <summary>Makes the role if it is missing, lets it sign in with this password only, and ends the connections made with another one.</summary>
    /// <param name="password">The password; the database gets a verifier of it, never the password itself.</param>
    /// <param name="seen">The <see cref="BiAccessState.Version"/> that who asks has seen: of two at once only one gets a password.</param>
    /// <param name="version">The next one.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What came of it; only <see cref="BiAccessOutcome.Done"/> changed anything.</returns>
    Task<BiAccessOutcome> EnableAsync(string password, string? seen, string version, CancellationToken ct);

    /// <summary>Takes the password and the right to sign in away, and ends the connections.</summary>
    /// <param name="version">The next <see cref="BiAccessState.Version"/>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What came of it; only <see cref="BiAccessOutcome.Done"/> changed anything.</returns>
    Task<BiAccessOutcome> DisableAsync(string version, CancellationToken ct);
}

/// <summary>What came of a change of the BI access.</summary>
public enum BiAccessOutcome
{
    /// <summary>It is as asked.</summary>
    Done,

    /// <summary>The database user of the node may not make or change the role.</summary>
    NotAllowed,

    /// <summary>There is a role of that name that can do more than read the views.</summary>
    RoleUnsafe,

    /// <summary>The views are not made yet.</summary>
    NotReady,

    /// <summary>Somebody else has changed the access since.</summary>
    Changed,
}

/// <summary>The BI access of one database.</summary>
/// <param name="Role">The name of the role.</param>
/// <param name="ViewsReady">Whether the views are there.</param>
/// <param name="RoleExists">Whether the role is there.</param>
/// <param name="Enabled">Whether the role can sign in.</param>
/// <param name="Unsafe">Whether the role can do more than read the views.</param>
/// <param name="CanManage">Whether the database user of the node may make or change the role.</param>
/// <param name="Connections">How many connections the role has now.</param>
/// <param name="Commands">Where the node may not: what an administrator of the database has to run.</param>
public sealed record BiAccessState(string Role, bool ViewsReady, bool RoleExists, bool Enabled, bool Unsafe, bool CanManage, int Connections, BiAccessCommands? Commands)
{
    /// <summary>Gets another value after each change that the node made; <see langword="null"/> before the first.</summary>
    public string? Version { get; init; }

    /// <summary>
    /// Gets what an administrator of the database runs to take the ways to write from the role that are open to everybody (temporary tables, large
    /// objects…); <see langword="null"/> when none is.
    /// </summary>
    public string? Close { get; init; }
}

/// <summary>What an administrator of the database runs where the node may not.</summary>
/// <param name="Enable">To make the role and let it sign in.</param>
/// <param name="Renew">To give it another password.</param>
/// <param name="Disable">To switch it off.</param>
public sealed record BiAccessCommands(string Enable, string Renew, string Disable);
