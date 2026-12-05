using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Rights.Internal.Copy;

/// <summary>The user facts the rights copy reads and the fields it writes (adapted from the IDN directory).</summary>
internal interface ICopyDirectory
{
    CopyUser? Find(UserId id);

    Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, UserId actor, CancellationToken ct);
}

/// <summary>A user as the rights copy sees it.</summary>
/// <param name="Id">The id.</param>
/// <param name="DisplayName">The display name.</param>
/// <param name="Kind">The kind (template users are copy sources).</param>
/// <param name="Enabled">Enabled flag.</param>
/// <param name="Administrator">Administrator flag.</param>
/// <param name="AllowedClients">Client access.</param>
/// <param name="Workstations">Allowed workstations.</param>
/// <param name="SessionPolicy">Session policy.</param>
/// <param name="Language">Language.</param>
/// <param name="Mfa">MFA policy.</param>
/// <param name="Version">Row version.</param>
internal sealed record CopyUser(UserId Id, string DisplayName, UserKind Kind, bool Enabled, bool Administrator, IReadOnlySet<ClientKind> AllowedClients,
    IReadOnlyList<string> Workstations, SessionPolicy SessionPolicy, string Language, MfaPolicy Mfa, long Version);

/// <summary>Adapter over <see cref="IUserDirectory"/>.</summary>
internal sealed class DirectoryCopyUsers(IUserDirectory directory) : ICopyDirectory
{
    public CopyUser? Find(UserId id) => directory.Get(id).TryGetValue(out var u, out _)
        ? new CopyUser(u.Id, u.DisplayName, u.Kind, u.Enabled, u.Administrator, u.AllowedClients, u.AllowedWorkstations, u.SessionPolicy, u.Language, u.Mfa, u.Version)
        : null;

    public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, UserId actor, CancellationToken ct) =>
        directory.UpdateAsync(id, update, expectedVersion, new ChangeContext(actor, "rights-copy"), ct);
}
