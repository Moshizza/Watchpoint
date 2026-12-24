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
/// The <c>approvals</c> topic (spec CMD §11): filter <c>{}</c>. The snapshot holds the commands awaiting approval that the
/// subscriber may approve (not their own, <see cref="ICommandAuthorizer.CanApprove"/>); a delta is the command DTO when one
/// starts waiting, and once more when it leaves <see cref="CommandState.AwaitingApproval"/> (approved, refused, expired,
/// cancelled), so that the client drops it. Per-node sequence: no resume.
/// </summary>
internal sealed class ApprovalsTopic : ILiveTopic
{
    private readonly CommandDirectory _directory;
    private readonly ICommandAuthorizer _authorizer;
    private readonly TimeProvider _time;
    private readonly IUserNames _names;
    private readonly LiveFeed<Command> _feed;

    public ApprovalsTopic(CommandDirectory directory, ICommandAuthorizer authorizer, IUserNames names, TimeProvider time, ILogger<ApprovalsTopic>? logger = null)
    {
        _directory = directory;
        _authorizer = authorizer;
        _time = time;
        _names = names;
        _feed = new LiveFeed<Command>(Name, logger);

        // For the life of the node: the changes of one command come in order, from its partition.
        directory.Changed += _feed.Publish;
    }

    public string Name => "approvals";

    public PermissionCode? Permission => null;

    public bool OperationRead => true;

    public bool Coalescable => false;

    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(CommandLiveItem)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        return ValueTask.FromResult(Result.Success<ILiveSubscription>(new Subscription(this, user.UserId, sink)));
    }

    private bool MayApprove(UserId user, Command command) =>
        command is { State: CommandState.AwaitingApproval } && command.Issuer.Identity != user && _authorizer.CanApprove(user, command, _time.GetUtcNow());

    private sealed class Subscription(ApprovalsTopic topic, UserId user, ILiveSink sink) : LiveSubscription<Command>(topic._feed, sink)
    {
        // The commands sent as pending: their next change is sent once more, whatever it is.
        private readonly HashSet<CommandId> _sent = [];

        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            var pending = topic._directory.All(topic._time.GetUtcNow()).Where(c => topic.MayApprove(user, c))
                .OrderBy(c => c.RequestedAt).Take(LiveFilters.MaxSnapshot).ToList();
            _sent.Clear();
            _sent.UnionWith(pending.Select(c => c.Id));
            return ValueTask.FromResult<IReadOnlyList<object>>([.. pending.Select(c => (object)CommandLiveItem.Of(c, topic._names))]);
        }

        protected override ValueTask DeliverAsync(long sequence, Command change, CancellationToken ct)
        {
            var pending = topic.MayApprove(user, change);
            if (pending)
            {
                _sent.Add(change.Id);
            }

            if (pending || _sent.Remove(change.Id))
            {
                Sink.Delta(sequence, CommandLiveItem.Of(change, topic._names), null);
            }

            return ValueTask.CompletedTask;
        }
    }
}
