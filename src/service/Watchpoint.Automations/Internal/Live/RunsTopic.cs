using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Automations.Internal.Live;

/// <summary>
/// The <c>automationRuns</c> topic (spec AUT §10): the runs that are not over, of the automations whose whole place the subscriber may see, and every change of one,
/// also its end. Every node knows the runs from the log. Per-node sequence: no resume.
/// </summary>
internal sealed class RunsTopic : ILiveTopic
{
    /// <summary>As the topics of the commands.</summary>
    private const int MaxSnapshot = 1_000;

    private readonly RunStore _runs;
    private readonly AutomationCatalog _catalog;
    private readonly AutomationControl _control;
    private readonly LiveFeed<AutomationRunId> _feed;

    public RunsTopic(RunStore runs, AutomationCatalog catalog, AutomationControl control, ILogger<RunsTopic>? logger = null)
    {
        _runs = runs;
        _catalog = catalog;
        _control = control;
        _feed = new LiveFeed<AutomationRunId>(Name, logger);

        // For the life of the node.
        runs.Changed += _feed.Publish;
    }

    public string Name => "automationRuns";

    public PermissionCode? Permission => PermissionCode.FromTrusted(AutomationPermissions.View);

    public bool OperationRead => true;

    public bool Coalescable => true;

    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(AutomationRunLiveItem)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        return ValueTask.FromResult(Result.Success<ILiveSubscription>(new Subscription(this, user.UserId, sink)));
    }

    /// <summary>How a run stands; <see langword="null"/>: it is forgotten already, or not for this user.</summary>
    private AutomationRunLiveItem? ItemOf(AutomationRunId run, UserId user)
    {
        var place = _runs.PlaceOf(run);
        (AutomationId Automation, string Status, IReadOnlyList<string> At)? now = place switch
        {
            { Open: { } open } => (open.Automation, open.IsHeld ? "held" : "running", open.Places),
            { Queued: { } queued } => (queued.Automation, "queued", []),
            { Asked: { } asked } => (asked.Automation, "requested", []),
            { Ended: { } ended } => (ended.Automation, "ended", []),
            _ => null,
        };
        return now is { } n && _control.May(user, AutomationPermissions.View, _catalog.All.GetValueOrDefault(n.Automation))
            ? new AutomationRunLiveItem(run.Value, n.Automation.Value, n.Status, n.At) : null;
    }

    private sealed class Subscription(RunsTopic topic, UserId user, ILiveSink sink) : LiveSubscription<AutomationRunId>(topic._feed, sink)
    {
        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<object>>(
            [.. topic._runs.Open().Select(r => r.Id).Concat(topic._runs.Queued().Select(r => r.Run)).Concat(topic._runs.Asked().Select(r => r.Run)).Distinct()
                .Select(r => topic.ItemOf(r, user)).OfType<AutomationRunLiveItem>().Where(i => i.Status != "ended").Take(MaxSnapshot)]);

        protected override ValueTask DeliverAsync(long sequence, AutomationRunId change, CancellationToken ct)
        {
            if (topic.ItemOf(change, user) is { } item)
            {
                Sink.Delta(sequence, item, change.Value.ToString("N"));
            }

            return ValueTask.CompletedTask;
        }
    }
}
