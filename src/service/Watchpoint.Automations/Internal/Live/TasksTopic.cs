using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Automations.Internal.Live;

/// <summary>
/// The <c>automationTasks</c> topic (spec AUT §10): the open questions the subscriber may answer, and once more each of them when it does not wait any more.
/// Per-node sequence: no resume.
/// </summary>
internal sealed class TasksTopic : ILiveTopic
{
    /// <summary>As the topics of the commands.</summary>
    private const int MaxSnapshot = 1_000;

    private readonly OperatorQuestions _questions;
    private readonly LiveFeed<AutomationRunId> _feed;

    public TasksTopic(RunStore runs, OperatorQuestions questions, ILogger<TasksTopic>? logger = null)
    {
        _questions = questions;
        _feed = new LiveFeed<AutomationRunId>(Name, logger);

        // For the life of the node.
        runs.Changed += _feed.Publish;
    }

    public string Name => "automationTasks";

    public PermissionCode? Permission => PermissionCode.FromTrusted(AutomationPermissions.Answer);

    public bool OperationRead => true;

    public bool Coalescable => false;

    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(AutomationTaskLiveItem)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        return ValueTask.FromResult(Result.Success<ILiveSubscription>(new Subscription(this, new Caller(user.UserId, user.SessionId, user.ClientKind, user.WorkstationId), sink)));
    }

    private sealed class Subscription(TasksTopic topic, Caller caller, ILiveSink sink) : LiveSubscription<AutomationRunId>(topic._feed, sink)
    {
        /// <summary>The questions the subscriber was told about, by run.</summary>
        private readonly Dictionary<Guid, HashSet<int>> _sent = [];

        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            var open = topic._questions.For(caller).Take(MaxSnapshot).ToList();
            _sent.Clear();
            foreach (var run in open.GroupBy(q => q.Run.Id.Value))
            {
                _sent[run.Key] = [.. run.Select(q => q.Step.Number)];
            }

            return ValueTask.FromResult<IReadOnlyList<object>>([.. open.Select(q => new AutomationTaskLiveItem(q.Run.Id.Value, q.Step.Number, true))]);
        }

        protected override ValueTask DeliverAsync(long sequence, AutomationRunId change, CancellationToken ct)
        {
            HashSet<int> open = [.. topic._questions.For(caller).Where(q => q.Run.Id == change).Select(q => q.Step.Number)];
            var before = _sent.GetValueOrDefault(change.Value) ?? [];
            object[] changes =
            [
                .. before.Except(open).Select(n => new AutomationTaskLiveItem(change.Value, n, false)),
                .. open.Except(before).Select(n => new AutomationTaskLiveItem(change.Value, n, true)),
            ];
            if (open.Count > 0)
            {
                _sent[change.Value] = open;
            }
            else
            {
                _sent.Remove(change.Value);
            }

            // Under one sequence, so in one message.
            if (changes.Length > 0)
            {
                Sink.Delta(sequence, new Batch(changes), null);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed record Batch(IReadOnlyList<object> Items) : ILiveDeltaBatch;
}
