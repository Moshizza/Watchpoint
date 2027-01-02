using System.Collections.Concurrent;
using System.Data.Common;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Tests;

/// <summary>The revisions of the configuration in memory: a test writes for "another node" with <see cref="Raise"/>.</summary>
internal sealed class FakeRevisionStore : IRevisionStore
{
    private readonly ConcurrentDictionary<string, long> _revisions = new(StringComparer.Ordinal);

    public List<string> Events { get; set; } = [];

    public bool Down { get; set; }

    public int Reads { get; private set; }

    /// <summary>What the transaction of a publish wrote itself.</summary>
    public HashSet<string> WrittenByPublish { get; } = [];

    /// <summary>Runs after the check in a transaction, right before its commit.</summary>
    public Action<DbTransaction>? AtTheCommit { get; set; }

    public void Raise(string part) => _revisions.AddOrUpdate(part, 1, (_, r) => r + 1);

    public Task InstallAsync(IReadOnlyCollection<RevisionedTable> tables, CancellationToken ct)
    {
        Events.Add("install revisions");
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, long>> ReadAsync(CancellationToken ct)
    {
        Reads++;
        return Down
            ? throw new InvalidOperationException("no database")
            : Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>(_revisions));
    }

    public Task<IReadOnlyDictionary<string, PartRevision>> ReadAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        var revisions = _revisions.ToDictionary(r => r.Key,
            r => new PartRevision(WrittenByPublish.Contains(r.Key) ? r.Value - 1 : r.Value, r.Value), StringComparer.Ordinal);
        AtTheCommit?.Invoke(transaction);
        return Task.FromResult<IReadOnlyDictionary<string, PartRevision>>(revisions);
    }
}
