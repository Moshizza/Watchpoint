using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
internal sealed class DraftsTopic(
    DraftChangeFeed feed, IDraftRepository repository, IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer, ILogger<DraftsTopic>? logger = null) : ILiveTopic
{
    private const int MaxIds = 500;
    private const int MaxSnapshot = 1_000;
    private readonly Lock _gate = new();
    private readonly ILogger _logger = logger ?? NullLogger<DraftsTopic>.Instance;
    private long _sequence;

    private DraftChangeFeed Feed { get; } = feed;

    private IDraftRepository Repository { get; } = repository;

    public string Name => "drafts";

    public PermissionCode? Permission => null;

    public bool Coalescable => false;

    public int? MaxPerConnection => null;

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
            if (types.Find(typeName) is not { } type || !await authorizer.IsAllowedAsync(user, type.PermissionFor(ConfigAccess.Publish), null, ct).ConfigureAwait(false))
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

    private long Current()
    {
        lock (_gate)
        {
            return _sequence;
        }
    }

    private void Next(Action<long> send)
    {
        lock (_gate)
        {
            send(++_sequence);
        }
    }

    private sealed class Subscription(DraftsTopic topic, UserId user, HashSet<Guid>? ids, ILiveSink sink) : ILiveSubscription
    {
        // The drafts sent to the client: their next change is sent once more, even when it hides them.
        private readonly ConcurrentDictionary<Guid, byte> _sent = new();
        private HashSet<Guid>? _ids = ids;
        private bool _observing;

        public async ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            topic.Feed.Changed += OnChange;
            _observing = true;
            return new SubscribeOutcome(false, await SendSnapshotAsync(ct).ConfigureAwait(false));
        }

        public async ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            if (!IdsOf(filter).TryGetValue(out var ids, out var error))
            {
                return error;
            }

            _ids = ids;
            await SendSnapshotAsync(ct).ConfigureAwait(false);
            return Result.Success();
        }

        public async ValueTask ResyncAsync(string reason, CancellationToken ct)
        {
            sink.Resync(reason);
            await SendSnapshotAsync(ct).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync()
        {
            if (_observing)
            {
                topic.Feed.Changed -= OnChange;
            }

            return ValueTask.CompletedTask;
        }

        private async Task<long> SendSnapshotAsync(CancellationToken ct)
        {
            var sequence = topic.Current();
            var candidates = new List<Draft>();
            if (_ids is { } wanted)
            {
                foreach (var id in wanted)
                {
                    if (await topic.Repository.GetAsync(DraftId.From(id), ct).ConfigureAwait(false) is { } draft)
                    {
                        candidates.Add(draft);
                    }
                }
            }
            else
            {
                candidates.AddRange(await topic.Repository.ListAsync(user, ownedOnly: false, ct).ConfigureAwait(false));
                candidates.AddRange(await topic.Repository.ListByStatusAsync(DraftStatus.AwaitingApproval, ct).ConfigureAwait(false));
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

            _sent.Clear();
            var items = visible.OrderByDescending(d => d.UpdatedAt).Take(MaxSnapshot).ToList();
            foreach (var draft in items)
            {
                _sent[draft.Id.Value] = 0;
            }

            sink.SendSnapshot(sequence, [.. items.Select(d => (object)DraftSummaryDto.Of(d))]);
            return sequence;
        }

        private void OnChange(Draft draft)
        {
            if (_ids is { } wanted && !wanted.Contains(draft.Id.Value))
            {
                return;
            }

            // Runs synchronously while the rights check does (in memory), which keeps the deltas in the order of the changes.
            _ = SendAsync(draft);
        }

        private async Task SendAsync(Draft draft)
        {
            try
            {
                Send(draft, await topic.SeesAsync(user, draft, CancellationToken.None).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ConfigurationLog.DraftTopicFailed(topic._logger, draft.Id.Value, ex);
            }
        }

        private void Send(Draft draft, bool sees)
        {
            if (sees)
            {
                _sent[draft.Id.Value] = 0;
            }
            else if (!_sent.TryRemove(draft.Id.Value, out _))
            {
                return;
            }

            topic.Next(sequence => sink.Delta(sequence, DraftSummaryDto.Of(draft), null));
        }
    }
}
