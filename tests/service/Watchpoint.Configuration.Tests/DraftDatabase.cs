using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Tests;

/// <summary>The database of the drafts, which can go away: then no draft is changed.</summary>
internal sealed class DraftDatabase(IDraftRepository inner) : IDraftRepository
{
    /// <summary>Whether it is away for this new state of a draft.</summary>
    public Func<Draft, bool> Away { get; set; } = _ => false;

    /// <summary>Whether it is away for everything, also for reading.</summary>
    public bool Gone { get; set; }

    private IDraftRepository Inner => Gone ? throw new DatabaseAwayException() : inner;

    public Task AddAsync(Draft draft, bool hidden, CancellationToken ct) => Inner.AddAsync(draft, hidden, ct);

    public Task<Draft?> GetAsync(DraftId id, CancellationToken ct) => Inner.GetAsync(id, ct);

    public Task<bool> IsHiddenAsync(DraftId id, CancellationToken ct) => Inner.IsHiddenAsync(id, ct);

    public Task<bool> TryReplaceAsync(Draft draft, long expectedVersion, IReadOnlyList<DraftSecretRef>? secrets, CancellationToken ct) =>
        Away(draft) ? throw new DatabaseAwayException() : Inner.TryReplaceAsync(draft, expectedVersion, secrets, ct);

    public Task<bool> TrySetProblemsAsync(DraftId id, long version, IReadOnlyList<Problem> problems, CancellationToken ct) => Inner.TrySetProblemsAsync(id, version, problems, ct);

    public Task<IReadOnlyList<Draft>> ListAsync(UserId user, bool ownedOnly, CancellationToken ct) => Inner.ListAsync(user, ownedOnly, ct);

    public Task<IReadOnlyList<DraftSecretRef>> GetSecretsAsync(DraftId id, CancellationToken ct) => Inner.GetSecretsAsync(id, ct);

    public Task<IReadOnlyList<Draft>> ListByStatusAsync(DraftStatus status, CancellationToken ct) => Inner.ListByStatusAsync(status, ct);
}

/// <summary>What the driver throws when the database is not there.</summary>
internal sealed class DatabaseAwayException() : System.Data.Common.DbException("planned: the database is away")
{
    public override bool IsTransient => true;
}

/// <summary>What the driver throws when the database ended the transaction because of another one. The connection stays.</summary>
internal sealed class CollisionException() : System.Data.Common.DbException("planned: deadlock detected")
{
    public override bool IsTransient => true;

    public override string SqlState => "40P01";
}
