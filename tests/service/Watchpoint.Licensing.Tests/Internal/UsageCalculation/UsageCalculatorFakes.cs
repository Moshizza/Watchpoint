using Microsoft.Extensions.Logging;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;

namespace Watchpoint.Licensing.Tests.Internal.UsageCalculation;

internal sealed class FakeLicenceClassResolver : IDeviceLicenceClassResolver
{
    public Dictionary<TypeRef, LicenceClass> Classes { get; } = [];

    public LicenceClass? Resolve(TypeRef type) => Classes.TryGetValue(type, out var value) ? value : null;

    public Dictionary<TypeRef, Category> Categories { get; } = [];

    public Category? CategoryOf(TypeRef type) => Categories.TryGetValue(type, out var value) ? value : null;
}

internal sealed class FakeMobileUserSightings : IMobileUserSightings
{
    public Dictionary<Guid, DateTimeOffset> LastSeen { get; } = [];

    public Exception? Failure { get; set; }

    public Task RecordSeenAsync(UserId user, DateTimeOffset at, CancellationToken ct)
    {
        if (Failure is not null)
        {
            return Task.FromException(Failure);
        }

        if (!LastSeen.TryGetValue(user.Value, out var existing) || at > existing)
        {
            LastSeen[user.Value] = at;
        }

        return Task.CompletedTask;
    }

    /// <summary>Holds the counts until completed.</summary>
    public TaskCompletionSource? Hold { get; set; }

    /// <summary>The number of counts started.</summary>
    public int Counting { get; private set; }

    public async Task<IReadOnlyList<Guid>> SeenSinceAsync(DateTimeOffset since, CancellationToken ct)
    {
        Counting++;
        await (Hold?.Task ?? Task.CompletedTask);
        return [.. LastSeen.Where(s => s.Value >= since).Select(s => s.Key)];
    }

    public Task CorrectAsync(DateTimeOffset now, CancellationToken ct)
    {
        foreach (var user in LastSeen.Where(s => s.Value > now).Select(s => s.Key).ToList())
        {
            LastSeen[user] = now;
        }

        return Task.CompletedTask;
    }
}

/// <summary>The users of a site, by id.</summary>
internal sealed class FakeUserDirectory : IUserDirectory
{
    public Dictionary<UserId, User> Users { get; } = [];

    public event EventHandler<UserChangedEventArgs>? Changed
    {
        add { }
        remove { }
    }

    public User Add(bool administrator = false, UserKind kind = UserKind.Person)
    {
        var user = new User(UserId.New(), "a", "A", null, null, "en", null, kind, true, administrator, AuthSource.Local, null, null, null, null,
            new HashSet<ClientKind>(), [], null!, default!, null, false, null, null, 0);
        return Users[user.Id] = user;
    }

    public Result<User> Get(UserId id) => Users.TryGetValue(id, out var user) ? user : Error.NotFound("identity.user.not_found");

    public Result<User> FindByLogin(string login) => throw new NotSupportedException();

    public Page<User> Query(UserQuery query, PageRequest page) => throw new NotSupportedException();

    public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> DeleteAsync(UserId id, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();
}

internal sealed class FakeRemoteHostsSource(int? count = 0) : IRemoteHostsSource
{
    public int? Count { get; set; } = count;

    public int? CountEnabled() => Count;
}

internal sealed class FakeFeatureUsageSource(params string[] keys) : IFeatureUsageSource
{
    public FeaturesInUse Now { get; set; } = new(new HashSet<string>(keys, StringComparer.Ordinal));

    public Task<FeaturesInUse> LookAsync(CancellationToken ct) => Task.FromResult(Now);
}

internal sealed class EventIdLogger : ILogger<UsageCalculator>
{
    public List<int> EventIds { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => EventIds.Add(eventId.Id);
}
