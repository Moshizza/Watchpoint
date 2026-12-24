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
/// subscriber may read (their own, or every group with <c>commands.viewAll</c>); then the group with its counters each
/// time the coordinator publishes progress (at most every 500 ms per group) and on completion, coalesced by group.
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
            var viewAll = await ViewsAllAsync(ct).ConfigureAwait(false);
            return [.. _ids.Select(id => topic._groups.View(CommandId.From(id))).OfType<CommandGroup>().Where(g => viewAll || IsOwn(g))
                .Select(g => (object)CommandGroupLiveItem.Of(g, topic._names))];
        }

        protected override async ValueTask DeliverAsync(long sequence, CommandId change, CancellationToken ct)
        {
            if (_ids.Contains(change.Value) && topic._groups.View(change) is { } group && (IsOwn(group) || await ViewsAllAsync(ct).ConfigureAwait(false)))
            {
                Sink.Delta(sequence, CommandGroupLiveItem.Of(group, topic._names), change.Value.ToString("N"));
            }
        }

        private bool IsOwn(CommandGroup group) => group.Issuer.Identity == user.UserId;

        /// <summary>Read for every message: a right taken away also stops the changes already queued.</summary>
        private ValueTask<bool> ViewsAllAsync(CancellationToken ct) => user.HasPermissionAsync(PermissionCode.FromTrusted(CommandsEndpoints.ViewAllPermission), ct);
    }
}
