using System.Text.Json;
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
internal sealed class CommandsTopic(CommandDirectory directory, TimeProvider time) : ILiveTopic
{
    private readonly LiveSequence _sequence = new();

    public string Name => "commands";

    public PermissionCode? Permission => null;

    public bool OperationRead => true;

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

    private sealed class Subscription(CommandsTopic topic, ICurrentUser user, Func<Command, bool> match, ILiveSink sink) : ILiveSubscription
    {
        private volatile Func<Command, bool> _match = match;
        private bool _observing;

        public ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            topic.Subscribe(OnChange);
            _observing = true;
            return ValueTask.FromResult(new SubscribeOutcome(false, SendSnapshot()));
        }

        public async ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var parsed = await ParseAsync(user, filter, ct).ConfigureAwait(false);
            if (!parsed.TryGetValue(out var next, out var error))
            {
                return error;
            }

            _match = next;
            sink.Resync("filterInvalidated");
            SendSnapshot();
            return Result.Success();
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
                topic.Unsubscribe(OnChange);
            }

            return ValueTask.CompletedTask;
        }

        private long SendSnapshot()
        {
            var sequence = topic._sequence.Current;
            var match = _match;
            var items = topic.Directory.All(topic.Time.GetUtcNow()).Where(match)
                .OrderByDescending(c => c.RequestedAt).Take(LiveFilters.MaxSnapshot)
                .Select(c => (object)CommandLiveItem.Of(c)).ToList();
            sink.SendSnapshot(sequence, items);
            return sequence;
        }

        private void OnChange(Command command)
        {
            if (_match(command))
            {
                topic._sequence.Next(sequence => sink.Delta(sequence, CommandLiveItem.Of(command), null));
            }
        }
    }

    private CommandDirectory Directory => directory;

    private TimeProvider Time => time;

    private void Subscribe(Action<Command> handler) => directory.Changed += handler;

    private void Unsubscribe(Action<Command> handler) => directory.Changed -= handler;
}
