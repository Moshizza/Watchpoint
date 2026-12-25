using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Reports.Internal.Runs;

/// <summary>
/// The person a report runs for after the request is over. Everything is asked for at the moment it is needed: who was disabled meanwhile has no
/// rights, who is no administrator any more has the rights of the others.
/// </summary>
internal sealed class ReportReader(UserId user, string? workstation, IUserDirectory users, IPermissionEvaluator evaluator, TimeProvider time) : ICurrentUser
{
    public bool IsAuthenticated => Now is not null;

    public UserId UserId => user;

    public SessionId SessionId => default;

    public ClientKind ClientKind => ClientKind.Api;

    public string? WorkstationId => workstation;

    public bool IsAdministrator => Now?.Administrator == true;

    public string Language => Now?.Language ?? "en";

    private User? Now => users.Get(user).TryGetValue(out var now, out _) && now.Enabled && !(now.ValidFrom > time.GetUtcNow()) && !(now.ValidUntil <= time.GetUtcNow()) ? now : null;

    public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => IsAuthenticated ? evaluator.HasPermissionAsync(this, permission, ct) : ValueTask.FromResult(false);

    public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) =>
        IsAuthenticated ? evaluator.GetVisibleScopeAsync(this, permission, ct) : ValueTask.FromResult<IVisibleScope>(Nothing.Instance);

    private sealed class Nothing : IVisibleScope
    {
        public static readonly Nothing Instance = new();

        public bool IsEverything => false;

        public IReadOnlySet<DeviceId>? Devices { get; } = new HashSet<DeviceId>();
    }
}
