using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal.Groups;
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
    private readonly LiveFeed<CommandId> _feed;

    public CommandGroupsTopic(GroupCommandCoordinator groups, ILogger<CommandGroupsTopic>? logger = null)
    {
        _groups = groups;
        _feed = new LiveFeed<CommandId>(Name, logger);

        // For the life of the node.
        groups.Progressed += _feed.Publish;
    }

    public string Name => "commandGroups";

    public PermissionCode? Permission => null;

    public bool Coalescable => true;

    public int? MaxPerConnection => null;

    public async ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        var ids = Parse(filter, out var error);
        if (error is not null)
        {
            return error;
        }

        var viewAll = await user.HasPermissionAsync(PermissionCode.FromTrusted(CommandsEndpoints.ViewAllPermission), ct).ConfigureAwait(false);
        return new Subscription(this, user.UserId, viewAll, ids!, sink);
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

    private sealed class Subscription(CommandGroupsTopic topic, UserId user, bool viewAll, HashSet<Guid> initial, ILiveSink sink) : LiveSubscription<CommandId>(topic._feed, sink)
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

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<object>>([.. _ids.Select(id => topic._groups.View(CommandId.From(id))).OfType<CommandGroup>().Where(Visible)
                .Select(g => (object)CommandGroupLiveItem.Of(g))]);

        protected override ValueTask DeliverAsync(long sequence, CommandId change, CancellationToken ct)
        {
            if (_ids.Contains(change.Value) && topic._groups.View(change) is { } group && Visible(group))
            {
                Sink.Delta(sequence, CommandGroupLiveItem.Of(group), change.Value.ToString("N"));
            }

            return ValueTask.CompletedTask;
        }

        private bool Visible(CommandGroup group) => viewAll || group.Issuer.Identity == user;
    }
}
