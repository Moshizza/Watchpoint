using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Actions;

/// <summary>The identity alarm actions run under (spec ALM §14–§15, site setting <c>Alarms:ActionIdentity</c>).</summary>
internal interface IAlarmActionIdentity
{
    /// <summary>Gets a value indicating whether an identity can be had (a user directory exists).</summary>
    bool Available { get; }

    /// <summary>Gets the identity, creating it on first use when it does not exist.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The user.</returns>
    Task<UserId> GetAsync(CancellationToken ct);
}

/// <summary>
/// The action identity (spec ALM §15): a Script user "Alarm actions" (login <see cref="Login"/>, no sign-in, not an administrator), created at first
/// start and kept in the alarm setting <see cref="SettingKey"/>. Its rights are those RGT gives it (M3); until then the fallback command
/// authorizer lets an enabled user run normal and sensitive commands.
/// </summary>
/// <param name="store">The alarm settings.</param>
/// <param name="logger">The logger.</param>
/// <param name="resolve">Resolves the user directory when first needed; <see langword="null"/> (no IDN) leaves command actions unavailable.</param>
internal sealed class AlarmActionIdentity(IAlarmRuleStore store, ILogger<AlarmActionIdentity> logger, Func<IUserDirectory?> resolve) : IAlarmActionIdentity, IDisposable
{
    private readonly Lazy<IUserDirectory?> _users = new(resolve);

    /// <summary>Initializes a new instance of the <see cref="AlarmActionIdentity"/> class with a user directory at hand.</summary>
    /// <param name="store">The settings store.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="users">The user directory; <see langword="null"/> (no IDN) leaves command actions unavailable.</param>
    public AlarmActionIdentity(IAlarmRuleStore store, ILogger<AlarmActionIdentity> logger, IUserDirectory? users = null)
        : this(store, logger, () => users)
    {
    }

    /// <summary>The setting key.</summary>
    public const string SettingKey = "Alarms:ActionIdentity";

    /// <summary>The login of the Script user.</summary>
    public const string Login = BuiltInUsers.AlarmActions;

    /// <summary>The display name of the Script user.</summary>
    public const string DisplayName = "Alarm actions";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private UserId? _current;

    /// <inheritdoc />
    public bool Available => _users.Value is not null;

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <inheritdoc />
    public async Task<UserId> GetAsync(CancellationToken ct)
    {
        if (_current is { } known)
        {
            return known;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _current ??= await EnsureAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<UserId> EnsureAsync(CancellationToken ct)
    {
        var directory = _users.Value ?? throw new InvalidOperationException("No user directory: alarm actions have no identity.");
        if (await store.GetSettingAsync(SettingKey, ct).ConfigureAwait(false) is { } json
            && JsonSerializer.Deserialize(json, Lifecycle.AlarmJson.Info<string>()) is { } text && Guid.TryParse(text, out var stored) && stored != Guid.Empty
            && directory.Get(UserId.From(stored)).IsSuccess)
        {
            return UserId.From(stored);
        }

        UserId id;
        if (directory.FindByLogin(Login).TryGetValue(out var existing, out _))
        {
            id = existing.Id;
        }
        else
        {
            var created = await directory.CreateAsync(new NewUser(Login, DisplayName, Kind: UserKind.Script, AuthSource: AuthSource.None,
                Notes: "Runs the commands of alarm actions (spec ALM §14)."), initialPassword: null, new ChangeContext(null, "alarms"), ct).ConfigureAwait(false);
            if (!created.TryGetValue(out id, out var error))
            {
                throw new InvalidOperationException($"The alarm action identity could not be created: {error.Code.Value}");
            }

            AlarmsLog.ActionIdentityCreated(logger, id.Value);
        }

        await store.SetSettingAsync(SettingKey, JsonSerializer.Serialize(id.Value.ToString(), Lifecycle.AlarmJson.Info<string>()), ct).ConfigureAwait(false);
        return id;
    }
}
