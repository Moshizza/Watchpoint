using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>The script user a script acts as, as it is now: one that is switched off may do nothing more.</summary>
internal sealed class ScriptIdentity(UserId user, IUserDirectory users, IPermissionEvaluator evaluator, TimeProvider time) : ICurrentUser
{
    private readonly User? _user = users.Get(user).TryGetValue(out var found, out _) ? found : null;

    public bool IsAuthenticated => _user is { } now && IsUsable(now, time.GetUtcNow());

    public UserId UserId => user;

    public SessionId SessionId => default;

    public ClientKind ClientKind => ClientKind.Api;

    public bool IsAdministrator => false;

    public string Language => _user?.Language ?? SupportedCultures.Default;

    public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) =>
        IsAuthenticated ? evaluator.HasPermissionAsync(this, permission, ct) : ValueTask.FromResult(false);

    public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) =>
        IsAuthenticated ? evaluator.GetVisibleScopeAsync(this, permission, ct) : ValueTask.FromResult<IVisibleScope>(Nothing.Instance);

    /// <summary>Whether a script can act as a user now.</summary>
    public static bool IsUsable(User user, DateTimeOffset now) => user is { Kind: UserKind.Script, Enabled: true } && !(user.ValidFrom > now) && !(user.ValidUntil <= now);

    private sealed class Nothing : IVisibleScope
    {
        public static readonly Nothing Instance = new();

        public bool IsEverything => false;

        public IReadOnlySet<DeviceId>? Devices { get; } = new HashSet<DeviceId>();
    }
}
