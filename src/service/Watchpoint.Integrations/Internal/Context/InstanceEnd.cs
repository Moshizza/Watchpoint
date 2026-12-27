using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integrations.Hosting.Contracts;

namespace Watchpoint.Integrations.Internal.Context;

/// <summary>
/// Whether an instance is over (spec IRT §7.2): an abandoned connector goes on running in process, beside its successor
/// (ADR-003), so from then on everything it reports or stores is refused, counted and logged once.
/// </summary>
internal sealed class InstanceEnd(Guid connection, Action count, ILogger logger)
{
    private int _ended;
    private int _logged;

    public void End() => Volatile.Write(ref _ended, 1);

    /// <summary>Whether what the instance just did is refused; counts it when it is.</summary>
    public bool Refuses()
    {
        if (Volatile.Read(ref _ended) == 0)
        {
            return false;
        }

        count();
        if (Interlocked.Exchange(ref _logged, 1) == 0)
        {
            IntegrationLog.EndedInstanceRefused(logger, connection);
        }

        return true;
    }
}

/// <summary>The connection store as one instance sees it: no write after the instance is over, the successor owns it.</summary>
internal sealed class InstanceStore(IConnectionStore store, InstanceEnd end) : IConnectionStore, IConditionalStore
{
    public ValueTask<byte[]?> GetAsync(string key, CancellationToken ct) => store.GetAsync(key, ct);

    public ValueTask SetAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct) =>
        end.Refuses() ? throw Refused() : store.SetAsync(key, value, ct);

    public ValueTask DeleteAsync(string key, CancellationToken ct) =>
        end.Refuses() ? throw Refused() : store.DeleteAsync(key, ct);

    public ValueTask<bool> ReplaceAsync(string key, ReadOnlyMemory<byte>? value, IReadOnlyCollection<byte[]> known, CancellationToken ct) =>
        end.Refuses() ? throw Refused() : ((IConditionalStore)store).ReplaceAsync(key, value, known, ct);

    private static InvalidOperationException Refused() => new("This connector instance has ended: its store is read-only.");
}
