using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Tests;

/// <summary>The database of the drafts, which can go away: then no draft is changed.</summary>
internal sealed class DraftDatabase(IDraftRepository inner) : IDraftRepository
{
    /// <summary>Whether it is away for this new state of a draft.</summary>
    public Func<Draft, bool> Away { get; set; } = _ => false;

    public Task AddAsync(Draft draft, bool hidden, CancellationToken ct) => inner.AddAsync(draft, hidden, ct);

    public Task<Draft?> GetAsync(DraftId id, CancellationToken ct) => inner.GetAsync(id, ct);

    public Task<bool> IsHiddenAsync(DraftId id, CancellationToken ct) => inner.IsHiddenAsync(id, ct);

    public Task<bool> TryReplaceAsync(Draft draft, long expectedVersion, IReadOnlyList<DraftSecretRef>? secrets, CancellationToken ct) =>
        Away(draft) ? throw new DatabaseAwayException() : inner.TryReplaceAsync(draft, expectedVersion, secrets, ct);

    public Task<bool> TrySetProblemsAsync(DraftId id, long version, IReadOnlyList<Problem> problems, CancellationToken ct) => inner.TrySetProblemsAsync(id, version, problems, ct);

    public Task<IReadOnlyList<Draft>> ListAsync(UserId user, bool ownedOnly, CancellationToken ct) => inner.ListAsync(user, ownedOnly, ct);

    public Task<IReadOnlyList<DraftSecretRef>> GetSecretsAsync(DraftId id, CancellationToken ct) => inner.GetSecretsAsync(id, ct);

    public Task<IReadOnlyList<Draft>> ListByStatusAsync(DraftStatus status, CancellationToken ct) => inner.ListByStatusAsync(status, ct);
}

/// <summary>What the driver throws when the database is not there.</summary>
internal sealed class DatabaseAwayException() : System.Data.Common.DbException("planned: the database is away")
{
    public override bool IsTransient => true;
}
