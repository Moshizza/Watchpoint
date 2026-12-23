using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Commands.Contracts;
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
    private readonly CommandDirectory _directory;
    private readonly TimeProvider _time;
    private readonly LiveFeed<Command> _feed;

    public CommandsTopic(CommandDirectory directory, TimeProvider time, ILogger<CommandsTopic>? logger = null)
    {
        _directory = directory;
        _time = time;
        _feed = new LiveFeed<Command>(Name, logger);

        // For the life of the node: the changes of one command come in order, from its partition.
        directory.Changed += _feed.Publish;
    }

    public string Name => "commands";

    public PermissionCode? Permission => null;

    public bool Coalescable => false;

    public int? MaxPerConnection => null;

    public async ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        var parsed = await ParseAsync(user, filter, ct).ConfigureAwait(false);
        return parsed.TryGetValue(out var match, out var error) ? new Subscription(this, user, match, sink) : error;
    }

    /// <summary>The filter as a predicate over commands, the caller's rights applied.</summary>
    private static async ValueTask<Result<Func<Command, bool>>> ParseAsync(ICurrentUser user, JsonElement filter, CancellationToken ct)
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

        var self = user.UserId;
        if (mine)
        {
            return Result.Success<Func<Command, bool>>(c => c.Issuer.Identity == self);
        }

        var viewAll = PermissionCode.FromTrusted(CommandsEndpoints.ViewAllPermission);
        var mayViewAll = await user.HasPermissionAsync(viewAll, ct).ConfigureAwait(false);
        if (all && !mayViewAll)
        {
            return CommonErrors.Forbidden(viewAll);
        }

        var scope = mayViewAll ? await user.GetVisibleScopeAsync(viewAll, ct).ConfigureAwait(false) : null;
        bool Others(Command c) => scope is not null && (scope.IsEverything || scope.Devices?.Contains(c.Target) == true);
        if (all)
        {
            return Result.Success<Func<Command, bool>>(c => c.Issuer.Identity == self || Others(c));
        }

        var wanted = devices!.Select(DeviceId.From).ToHashSet();
        return Result.Success<Func<Command, bool>>(c => wanted.Contains(c.Target) && (c.Issuer.Identity == self || Others(c)));
    }

    private sealed class Subscription(CommandsTopic topic, ICurrentUser user, Func<Command, bool> match, ILiveSink sink) : LiveSubscription<Command>(topic._feed, sink)
    {
        private Func<Command, bool> _match = match;

        public override async ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var parsed = await ParseAsync(user, filter, ct).ConfigureAwait(false);
            if (!parsed.TryGetValue(out var next, out var error))
            {
                return error;
            }

            await RestartAsync("filterInvalidated", () => _match = next, ct).ConfigureAwait(false);
            return Result.Success();
        }

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<object>>([.. topic._directory.All(topic._time.GetUtcNow()).Where(_match)
                .OrderByDescending(c => c.RequestedAt).Take(LiveFilters.MaxSnapshot)
                .Select(c => (object)CommandLiveItem.Of(c))]);

        protected override ValueTask DeliverAsync(long sequence, Command change, CancellationToken ct)
        {
            if (_match(change))
            {
                Sink.Delta(sequence, CommandLiveItem.Of(change), null);
            }

            return ValueTask.CompletedTask;
        }
    }
}
