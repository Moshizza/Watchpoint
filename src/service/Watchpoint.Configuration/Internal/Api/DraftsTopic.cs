using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Internal.Api;

/// <summary>Every stored change of a draft: entries, validation results, collaborators, status (raised by <see cref="NotifyingDraftRepository"/>).</summary>
internal sealed class DraftChangeFeed
{
    public event Action<Draft>? Changed;

    public void Raise(Draft draft) => Changed?.Invoke(draft);
}

/// <summary>Raises <see cref="DraftChangeFeed"/> after each change the inner repository stores.</summary>
internal sealed class NotifyingDraftRepository(IDraftRepository inner, DraftChangeFeed feed) : IDraftRepository
{
    public async Task AddAsync(Draft draft, bool hidden, CancellationToken ct)
    {
        await inner.AddAsync(draft, hidden, ct).ConfigureAwait(false);
        feed.Raise(draft);
    }

    public Task<Draft?> GetAsync(DraftId id, CancellationToken ct) => inner.GetAsync(id, ct);

    public async Task<bool> TryReplaceAsync(Draft draft, long expectedVersion, IReadOnlyList<DraftSecretRef>? secrets, CancellationToken ct)
    {
        var replaced = await inner.TryReplaceAsync(draft, expectedVersion, secrets, ct).ConfigureAwait(false);
        if (replaced)
        {
            feed.Raise(draft);
        }

        return replaced;
    }

    public async Task<bool> TrySetProblemsAsync(DraftId id, long version, IReadOnlyList<Problem> problems, CancellationToken ct)
    {
        var set = await inner.TrySetProblemsAsync(id, version, problems, ct).ConfigureAwait(false);
        if (set && await inner.GetAsync(id, ct).ConfigureAwait(false) is { } draft)
        {
            feed.Raise(draft);
        }

        return set;
    }

    public Task<IReadOnlyList<Draft>> ListAsync(UserId user, bool ownedOnly, CancellationToken ct) => inner.ListAsync(user, ownedOnly, ct);

    public Task<IReadOnlyList<DraftSecretRef>> GetSecretsAsync(DraftId id, CancellationToken ct) => inner.GetSecretsAsync(id, ct);

    public Task<IReadOnlyList<Draft>> ListByStatusAsync(DraftStatus status, CancellationToken ct) => inner.ListByStatusAsync(status, ct);
}

/// <summary>
/// The <c>drafts</c> live topic (spec CFG §6.1): filter <c>{ "ids": [...] }</c>, or <c>{}</c> for the caller's drafts. The caller sees
/// the drafts it owns or collaborates on, and those awaiting its approval (not requested by itself, with the publish permission of
/// each of their types). Snapshot and deltas are draft summaries (<c>id, name, owner, status, entryCount, errors, warnings, updatedAt,
/// version</c>): a delta on every entry change, validation result and status change (publishing, published, failed, discarded).
/// A draft that leaves the caller's view gets one last delta, so that the client drops it. Per-node sequence: no resume.
/// </summary>
internal sealed class DraftsTopic : ILiveTopic
{
    private const int MaxIds = 500;
    private const int MaxSnapshot = 1_000;
    private readonly IDraftRepository _repository;
    private readonly IConfigObjectTypeRegistry _types;
    private readonly IConfigurationAuthorizer _authorizer;
    private readonly LiveFeed<Draft> _changes;

    public DraftsTopic(
        DraftChangeFeed feed, IDraftRepository repository, IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer, ILogger<DraftsTopic>? logger = null)
    {
        _repository = repository;
        _types = types;
        _authorizer = authorizer;
        _changes = new LiveFeed<Draft>(Name, logger);

        // For the life of the node.
        feed.Changed += _changes.Publish;
    }

    public string Name => "drafts";

    public PermissionCode? Permission => null;

    public bool Coalescable => false;

    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(DraftLiveItem)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!IdsOf(filter).TryGetValue(out var ids, out var error))
        {
            return ValueTask.FromResult(Result.Failure<ILiveSubscription>(error));
        }

        if (user.ClientKind != Watchpoint.Identity.Contracts.ClientKind.Desktop)
        {
            return ValueTask.FromResult(Result.Failure<ILiveSubscription>(ConfigurationClientRule.Check(user.ClientKind).Error));
        }

        return ValueTask.FromResult(Result.Success<ILiveSubscription>(new Subscription(this, user.UserId, ids, sink)));
    }

    /// <summary>Whether <paramref name="user"/> sees <paramref name="draft"/> (owner, collaborator, or one of its approvers).</summary>
    internal async ValueTask<bool> SeesAsync(UserId user, Draft draft, CancellationToken ct)
    {
        if (draft.Status == DraftStatus.Discarded)
        {
            return false;
        }

        if (draft.Owner == user || draft.Collaborators.Contains(user))
        {
            return true;
        }

        if (draft.Status != DraftStatus.AwaitingApproval || draft.Approval?.RequestedBy == user)
        {
            return false;
        }

        foreach (var typeName in draft.Entries.Select(e => e.Ref.Type).Distinct(StringComparer.Ordinal))
        {
            if (_types.Find(typeName) is not { } type || !await _authorizer.IsAllowedAsync(user, type.PermissionFor(ConfigAccess.Publish), null, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    private static Result<HashSet<Guid>?> IdsOf(JsonElement filter)
    {
        if (filter.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || (filter.ValueKind == JsonValueKind.Object && !filter.TryGetProperty("ids", out _)))
        {
            return Result.Success<HashSet<Guid>?>(null);
        }

        if (filter.ValueKind != JsonValueKind.Object || filter.GetProperty("ids") is not { ValueKind: JsonValueKind.Array } array)
        {
            return ApiErrors.LiveFilterInvalid([FieldError.Create("/ids", CommonErrorCodes.ValueInvalidFormat)]);
        }

        if (array.GetArrayLength() > MaxIds)
        {
            return ApiErrors.LiveFilterInvalid([FieldError.Create("/ids", CommonErrorCodes.ValueOutOfRange, ("min", 0L), ("max", (long)MaxIds))]);
        }

        var ids = new HashSet<Guid>();
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || !Guid.TryParse(element.GetString(), out var id))
            {
                return ApiErrors.LiveFilterInvalid([FieldError.Create("/ids", CommonErrorCodes.ValueInvalidFormat)]);
            }

            ids.Add(id);
        }

        return ids;
    }

    private sealed class Subscription(DraftsTopic topic, UserId user, HashSet<Guid>? ids, ILiveSink sink) : LiveSubscription<Draft>(topic._changes, sink)
    {
        // The drafts sent to the client: their next change is sent once more, even when it hides them.
        private readonly HashSet<Guid> _sent = [];
        private HashSet<Guid>? _ids = ids;

        public override async ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            if (!IdsOf(filter).TryGetValue(out var next, out var error))
            {
                return error;
            }

            // A complete snapshot: it replaces what the client shows, so the drafts outside the new filter leave it.
            await RestartAsync(null, () => _ids = next, ct).ConfigureAwait(false);
            return Result.Success();
        }

        protected override async ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            var candidates = new List<Draft>();
            if (_ids is { } wanted)
            {
                foreach (var id in wanted)
                {
                    if (await topic._repository.GetAsync(DraftId.From(id), ct).ConfigureAwait(false) is { } draft)
                    {
                        candidates.Add(draft);
                    }
                }
            }
            else
            {
                candidates.AddRange(await topic._repository.ListAsync(user, ownedOnly: false, ct).ConfigureAwait(false));
                candidates.AddRange(await topic._repository.ListByStatusAsync(DraftStatus.AwaitingApproval, ct).ConfigureAwait(false));
            }

            var visible = new List<Draft>();
            foreach (var draft in candidates.DistinctBy(d => d.Id))
            {
                if (draft.Status is not (DraftStatus.Published or DraftStatus.Failed) || _ids is not null)
                {
                    if (await topic.SeesAsync(user, draft, ct).ConfigureAwait(false))
                    {
                        visible.Add(draft);
                    }
                }
            }

            var items = visible.OrderByDescending(d => d.UpdatedAt).Take(MaxSnapshot).ToList();
            _sent.Clear();
            _sent.UnionWith(items.Select(d => d.Id.Value));
            return [.. items.Select(d => (object)Item(d))];
        }

        private static DraftLiveItem Item(Draft draft) => new(JsonSerializer.Serialize(DraftSummaryDto.Of(draft), ApiJson.Options));

        protected override async ValueTask DeliverAsync(long sequence, Draft change, CancellationToken ct)
        {
            if (_ids is { } wanted && !wanted.Contains(change.Id.Value))
            {
                return;
            }

            var sees = await topic.SeesAsync(user, change, ct).ConfigureAwait(false);
            if (sees)
            {
                _sent.Add(change.Id.Value);
            }

            if (sees || _sent.Remove(change.Id.Value))
            {
                Sink.Delta(sequence, Item(change), null);
            }
        }
    }
}
