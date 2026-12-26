using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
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

    public async Task<int> CountSinceAsync(DateTimeOffset since, CancellationToken ct)
    {
        Counting++;
        await (Hold?.Task ?? Task.CompletedTask);
        return LastSeen.Values.Count(v => v >= since);
    }
}

internal sealed class FakeRemoteHostsSource(int count = 0) : IRemoteHostsSource
{
    public int CountEnabled() => count;
}

internal sealed class FakeFeatureUsageSource(params string[] keys) : IFeatureUsageSource
{
    public IReadOnlySet<string> InUse() => new HashSet<string>(keys, StringComparer.Ordinal);
}

internal sealed class EventIdLogger : ILogger<UsageCalculator>
{
    public List<int> EventIds { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => EventIds.Add(eventId.Id);
}
