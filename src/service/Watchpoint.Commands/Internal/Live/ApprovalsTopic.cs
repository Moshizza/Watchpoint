using System.Collections.Concurrent;
using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Commands.Internal.Live;

/// <summary>
/// The <c>approvals</c> topic (spec CMD §11): filter <c>{}</c>. The snapshot holds the commands awaiting approval that the
/// subscriber may approve (not their own, <see cref="ICommandAuthorizer.CanApprove"/>); a delta is the command DTO when one
/// starts waiting, and once more when it leaves <see cref="CommandState.AwaitingApproval"/> (approved, refused, expired,
/// cancelled), so that the client drops it. Per-node sequence: no resume.
/// </summary>
internal sealed class ApprovalsTopic(CommandDirectory directory, ICommandAuthorizer authorizer, TimeProvider time) : ILiveTopic
{
    private readonly LiveSequence _sequence = new();
    private readonly CommandDirectory _directory = directory;
    private readonly ICommandAuthorizer _authorizer = authorizer;
    private readonly TimeProvider _time = time;

    public string Name => "approvals";

    public PermissionCode? Permission => null;

    public bool OperationRead => true;

    public bool Coalescable => false;

    public int? MaxPerConnection => null;

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        return ValueTask.FromResult(Result.Success<ILiveSubscription>(new Subscription(this, user.UserId, sink)));
    }

    private bool MayApprove(UserId user, Command command) =>
        command is { State: CommandState.AwaitingApproval } && command.Issuer.Identity != user && _authorizer.CanApprove(user, command, _time.GetUtcNow());

    private sealed class Subscription(ApprovalsTopic topic, UserId user, ILiveSink sink) : ILiveSubscription
    {
        // The commands sent as pending: their next change is sent once more, whatever it is.
        private readonly ConcurrentDictionary<CommandId, byte> _sent = new();
        private bool _observing;

        public ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            topic._directory.Changed += OnChange;
            _observing = true;
            return ValueTask.FromResult(new SubscribeOutcome(false, SendSnapshot()));
        }

        public ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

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
                topic._directory.Changed -= OnChange;
            }

            return ValueTask.CompletedTask;
        }

        private long SendSnapshot()
        {
            var sequence = topic._sequence.Current;
            _sent.Clear();
            var pending = topic._directory.All(topic._time.GetUtcNow()).Where(c => topic.MayApprove(user, c))
                .OrderBy(c => c.RequestedAt).Take(LiveFilters.MaxSnapshot).ToList();
            foreach (var command in pending)
            {
                _sent[command.Id] = 0;
            }

            sink.SendSnapshot(sequence, [.. pending.Select(c => (object)CommandLiveItem.Of(c))]);
            return sequence;
        }

        private void OnChange(Command command)
        {
            var pending = topic.MayApprove(user, command);
            if (pending)
            {
                _sent[command.Id] = 0;
            }
            else if (!_sent.TryRemove(command.Id, out _))
            {
                return;
            }

            topic._sequence.Next(sequence => sink.Delta(sequence, CommandLiveItem.Of(command), null));
        }
    }
}
