using System.Collections.Concurrent;
using System.Text.Json;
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
internal sealed class CommandGroupsTopic(GroupCommandCoordinator groups) : ILiveTopic
{
    private readonly LiveSequence _sequence = new();
    private readonly GroupCommandCoordinator _groups = groups;

    public string Name => "commandGroups";

    public PermissionCode? Permission => null;

    public bool OperationRead => true;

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

    private sealed class Subscription(CommandGroupsTopic topic, UserId user, bool viewAll, HashSet<Guid> initial, ILiveSink sink) : ILiveSubscription
    {
        private readonly ConcurrentDictionary<CommandId, byte> _ids = new(initial.Select(i => new KeyValuePair<CommandId, byte>(CommandId.From(i), 0)));
        private bool _observing;

        public ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            topic._groups.Progressed += OnProgress;
            _observing = true;
            return ValueTask.FromResult(new SubscribeOutcome(false, SendSnapshot()));
        }

        public ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var ids = Parse(filter, out var error);
            if (error is not null)
            {
                return ValueTask.FromResult<Result>(error);
            }

            _ids.Clear();
            foreach (var id in ids!)
            {
                _ids[CommandId.From(id)] = 0;
            }

            sink.Resync("filterInvalidated");
            SendSnapshot();
            return ValueTask.FromResult(Result.Success());
        }

        public ValueTask ResyncAsync(string reason, CancellationToken ct)
        {
            sink.Resync(reason);
            SendSnapshot();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (_observing)
            {
                topic._groups.Progressed -= OnProgress;
            }

            return ValueTask.CompletedTask;
        }

        private long SendSnapshot()
        {
            var sequence = topic._sequence.Current;
            var items = _ids.Keys.Select(topic._groups.View).OfType<CommandGroup>().Where(Visible).Select(g => (object)CommandGroupLiveItem.Of(g)).ToList();
            sink.SendSnapshot(sequence, items);
            return sequence;
        }

        private bool Visible(CommandGroup group) => viewAll || group.Issuer.Identity == user;

        private void OnProgress(CommandId id)
        {
            if (_ids.ContainsKey(id) && topic._groups.View(id) is { } group && Visible(group))
            {
                topic._sequence.Next(sequence => sink.Delta(sequence, CommandGroupLiveItem.Of(group), id.Value.ToString("N")));
            }
        }
    }
}
