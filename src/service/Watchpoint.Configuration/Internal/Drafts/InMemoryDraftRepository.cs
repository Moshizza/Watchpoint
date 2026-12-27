using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Internal.Drafts;

/// <summary>Drafts in memory: compare-and-swap on the draft version, as the PostgreSQL store will do with <c>row_version</c>.</summary>
internal sealed class InMemoryDraftRepository(DraftFiles? files = null) : IDraftRepository
{
    private readonly Lock _gate = new();
    private readonly Dictionary<DraftId, Stored> _drafts = [];

    public async Task AddAsync(Draft draft, bool hidden, CancellationToken ct)
    {
        lock (_gate)
        {
            _drafts.Add(draft.Id, new Stored(draft, hidden, []));
        }

        await WriteFilesAsync(draft, ct).ConfigureAwait(false);
    }

    public Task<Draft?> GetAsync(DraftId id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_drafts.TryGetValue(id, out var stored) ? stored.Draft : null);
        }
    }

    public async Task<bool> TryReplaceAsync(Draft draft, long expectedVersion, IReadOnlyList<DraftSecretRef>? secrets, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_drafts.TryGetValue(draft.Id, out var stored) || stored.Draft.Version != expectedVersion)
            {
                return false;
            }

            _drafts[draft.Id] = stored with { Draft = draft with { RequiredFiles = [] }, Secrets = secrets ?? stored.Secrets };
        }

        await WriteFilesAsync(draft, ct).ConfigureAwait(false);
        return true;
    }

    private Task WriteFilesAsync(Draft draft, CancellationToken ct) => files?.WriteAsync(draft, null, null, ct) ?? Task.CompletedTask;

    public Task<bool> IsHiddenAsync(DraftId id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_drafts.TryGetValue(id, out var stored) && stored.Hidden);
        }
    }

    public Task<bool> TrySetProblemsAsync(DraftId id, long version, IReadOnlyList<Problem> problems, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_drafts.TryGetValue(id, out var stored) || stored.Draft.Version != version)
            {
                return Task.FromResult(false);
            }

            _drafts[id] = stored with { Draft = stored.Draft with { Problems = problems } };
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<Draft>> ListAsync(UserId user, bool ownedOnly, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Draft>>([.. _drafts.Values
                .Where(s => !s.Hidden && s.Draft.Status != DraftStatus.Discarded && (s.Draft.Owner == user || (!ownedOnly && s.Draft.Collaborators.Contains(user))))
                .Select(s => s.Draft)
                .OrderByDescending(d => d.CreatedAt)
                .ThenByDescending(d => d.Id)]);
        }
    }

    public Task<IReadOnlyList<DraftSecretRef>> GetSecretsAsync(DraftId id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_drafts.TryGetValue(id, out var stored) ? stored.Secrets : []);
        }
    }

    public Task<IReadOnlyList<Draft>> ListByStatusAsync(DraftStatus status, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Draft>>([.. _drafts.Values.Select(d => d.Draft).Where(d => d.Status == status)]);
        }
    }

    private sealed record Stored(Draft Draft, bool Hidden, IReadOnlyList<DraftSecretRef> Secrets);
}
