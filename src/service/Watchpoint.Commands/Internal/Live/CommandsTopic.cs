using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Commands.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Commands.Internal.Live;

/// <summary>
/// The <c>commands</c> topic (spec CMD §11): filter <c>{ "mine": true }</c>, <c>{ "deviceIds": [...] }</c> or
/// <c>{ "all": true }</c> (permission <c>commands.viewAll</c>). The snapshot holds the newest matching commands readable
/// now (active, or finished in the last 24 h); then the command DTO on every transition, not coalesced. A subscriber sees
/// its own commands, and the others' on the devices <c>commands.viewAll</c> covers. Per-node sequence: no resume.
/// </summary>
internal sealed class CommandsTopic : ILiveTopic
{
    private static readonly PermissionCode _viewAll = PermissionCode.FromTrusted(CommandsEndpoints.ViewAllPermission);
    private readonly CommandDirectory _directory;
    private readonly TimeProvider _time;
    private readonly IUserNames _names;
    private readonly LiveFeed<Command> _feed;

    public CommandsTopic(CommandDirectory directory, IUserNames names, TimeProvider time, ILogger<CommandsTopic>? logger = null)
    {
        _directory = directory;
        _time = time;
        _names = names;
        _feed = new LiveFeed<Command>(Name, logger);

        // For the life of the node: the changes of one command come in order, from its partition.
        directory.Changed += _feed.Publish;
    }

    public string Name => "commands";

    public PermissionCode? Permission => null;

    public bool OperationRead => true;

    public bool Coalescable => false;

    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(CommandLiveItem)];

    public async ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        var parsed = await ParseAsync(user, filter, ct).ConfigureAwait(false);
        return parsed.TryGetValue(out var selection, out var error) ? new Subscription(this, user, selection, sink) : error;
    }

    /// <summary>The parsed filter; the rights are not part of it, they are read for every message.</summary>
    private sealed record Selection(bool OwnOnly, HashSet<DeviceId>? Devices)
    {
        public bool Wants(Command command) => Devices is null || Devices.Contains(command.Target);
    }

    private static async ValueTask<Result<Selection>> ParseAsync(ICurrentUser user, JsonElement filter, CancellationToken ct)
    {
        var devices = LiveFilters.Ids(filter, "deviceIds", out var error);
        if (error is not null)
        {
            return error;
        }

        var mine = LiveFilters.Flag(filter, "mine");
        var all = LiveFilters.Flag(filter, "all");
        if ((mine ? 1 : 0) + (all ? 1 : 0) + (devices is null ? 0 : 1) != 1)
        {
            return ApiErrors.LiveFilterInvalid([FieldError.Create("/", CommonErrorCodes.ValueRequired)]);
        }

        if (all && !await user.HasPermissionAsync(_viewAll, ct).ConfigureAwait(false))
        {
            return CommonErrors.Forbidden(_viewAll);
        }

        return new Selection(mine, devices?.Select(DeviceId.From).ToHashSet());
    }

    /// <summary>What the user may see now: their own commands, and the others' on the devices <c>commands.viewAll</c> covers.</summary>
    private static async ValueTask<Func<Command, bool>> VisibleAsync(ICurrentUser user, Selection selection, CancellationToken ct)
    {
        var self = user.UserId;
        var scope = !selection.OwnOnly && await user.HasPermissionAsync(_viewAll, ct).ConfigureAwait(false)
            ? await user.GetVisibleScopeAsync(_viewAll, ct).ConfigureAwait(false)
            : null;
        return c => selection.Wants(c) && (c.Issuer.Identity == self || (scope is not null && (scope.IsEverything || scope.Devices?.Contains(c.Target) == true)));
    }

    private sealed class Subscription(CommandsTopic topic, ICurrentUser user, Selection initial, ILiveSink sink) : LiveSubscription<Command>(topic._feed, sink)
    {
        private Selection _selection = initial;

        public override async ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var parsed = await ParseAsync(user, filter, ct).ConfigureAwait(false);
            if (!parsed.TryGetValue(out var next, out var error))
            {
                return error;
            }

            await RestartAsync("filterInvalidated", () => _selection = next, ct).ConfigureAwait(false);
            return Result.Success();
        }

        protected override async ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            var visible = await VisibleAsync(user, _selection, ct).ConfigureAwait(false);
            return [.. topic._directory.All(topic._time.GetUtcNow()).Where(visible)
                .OrderByDescending(c => c.RequestedAt).Take(LiveFilters.MaxSnapshot)
                .Select(c => (object)CommandLiveItem.Of(c, topic._names))];
        }

        protected override async ValueTask DeliverAsync(long sequence, Command change, CancellationToken ct)
        {
            if (_selection.Wants(change) && (await VisibleAsync(user, _selection, ct).ConfigureAwait(false))(change))
            {
                Sink.Delta(sequence, CommandLiveItem.Of(change, topic._names), null);
            }
        }
    }
}
