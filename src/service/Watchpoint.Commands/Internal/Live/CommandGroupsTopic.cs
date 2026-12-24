using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal.Groups;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Commands.Internal.Live;

/// <summary>
/// The <c>commandGroups</c> topic (spec CMD §11): filter <c>{ "ids": [...] }</c>. The snapshot holds the listed groups the
/// subscriber may read (their own, or those with a device <c>commands.viewAll</c> covers), counted over those devices; then
/// the group again when the coordinator publishes progress (at most every 500 ms per group) or completion and these counts
/// changed, coalesced by group.
/// Per-node sequence: no resume.
/// </summary>
internal sealed class CommandGroupsTopic : ILiveTopic
{
    private readonly GroupCommandCoordinator _groups;
    private readonly IUserNames _names;
    private readonly LiveFeed<CommandId> _feed;

    public CommandGroupsTopic(GroupCommandCoordinator groups, IUserNames names, ILogger<CommandGroupsTopic>? logger = null)
    {
        _groups = groups;
        _names = names;
        _feed = new LiveFeed<CommandId>(Name, logger);

        // For the life of the node.
        groups.Progressed += _feed.Publish;
    }

    public string Name => "commandGroups";

    public PermissionCode? Permission => null;

    public bool OperationRead => true;

    public bool Coalescable => true;

    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(CommandGroupLiveItem)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        var ids = Parse(filter, out var error);
        return ValueTask.FromResult(error is null
            ? Result.Success<ILiveSubscription>(new Subscription(this, user, ids!, sink))
            : (Result<ILiveSubscription>)error);
    }

    private static HashSet<Guid>? Parse(JsonElement filter, out Error? error)
    {
        var ids = LiveFilters.Ids(filter, "ids", out error);
        if (error is null && ids is null)
        {
            error = ApiErrors.LiveFilterInvalid([FieldError.Create("/ids", CommonErrorCodes.ValueRequired)]);
        }

        return ids;
    }

    private sealed class Subscription(CommandGroupsTopic topic, ICurrentUser user, HashSet<Guid> initial, ILiveSink sink) : LiveSubscription<CommandId>(topic._feed, sink)
    {
        private readonly Dictionary<Guid, CommandGroupLiveItem> _sent = [];
        private HashSet<Guid> _ids = initial;

        public override async ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var ids = Parse(filter, out var error);
            if (error is not null)
            {
                return error;
            }

            await RestartAsync("filterInvalidated", () => _ids = ids!, ct).ConfigureAwait(false);
            return Result.Success();
        }

        protected override async ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            _sent.Clear();
            foreach (var id in _ids)
            {
                if (await ItemAsync(CommandId.From(id), ct).ConfigureAwait(false) is { } item)
                {
                    _sent[id] = item;
                }
            }

            return [.. _sent.Values];
        }

        protected override async ValueTask DeliverAsync(long sequence, CommandId change, CancellationToken ct)
        {
            // Unchanged for this subscriber: only hidden devices moved.
            if (_ids.Contains(change.Value) && await ItemAsync(change, ct).ConfigureAwait(false) is { } item
                && !(_sent.TryGetValue(change.Value, out var sent) && sent == item))
            {
                _sent[change.Value] = item;
                Sink.Delta(sequence, item, change.Value.ToString("N"));
            }
        }

        /// <summary>The group as the user may see it now; the rights are read for every message, so one taken away also stops the changes already queued.</summary>
        private async ValueTask<CommandGroupLiveItem?> ItemAsync(CommandId id, CancellationToken ct)
        {
            if (topic._groups.Find(id) is not { } group)
            {
                return null;
            }

            var visible = await CommandsEndpoints.GroupDevicesAsync(user, group.Request.Issuer.Identity, ct).ConfigureAwait(false);
            return topic._groups.Item(id, visible, topic._names);
        }
    }
}
