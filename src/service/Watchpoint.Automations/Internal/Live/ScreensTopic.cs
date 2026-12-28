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
/// The <c>automationScreens</c> topic (spec AUT §10): what automations show to the subscriber. No permission: who is named sees it, and each camera needs its own right.
/// Per-node sequence: no resume.
/// </summary>
internal sealed class ScreensTopic : ILiveTopic
{
    private readonly ScreenPanels _panels;
    private readonly LiveFeed<AutomationRunId> _feed;

    public ScreensTopic(RunStore runs, ScreenPanels panels, ILogger<ScreensTopic>? logger = null)
    {
        _panels = panels;
        _feed = new LiveFeed<AutomationRunId>(Name, logger);

        // For the life of the node.
        runs.ScreensChanged += _feed.Publish;
    }

    public string Name => "automationScreens";

    public PermissionCode? Permission => null;

    public bool OperationRead => true;

    public bool Coalescable => false;

    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(AutomationScreenLiveItem)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        return ValueTask.FromResult(Result.Success<ILiveSubscription>(new Subscription(this, new Caller(user.UserId, user.SessionId, user.ClientKind, user.WorkstationId), sink)));
    }

    private static AutomationScreenLiveItem Item(ScreensShownBody shown) => new(shown.Run.Value, shown.Number, shown.Automation.Value);

    private sealed class Subscription(ScreensTopic topic, Caller caller, ILiveSink sink) : LiveSubscription<AutomationRunId>(topic._feed, sink)
    {
        /// <summary>The panels the subscriber was told about.</summary>
        private HashSet<(Guid, int)> _sent = [];

        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            var open = topic._panels.For(caller);
            _sent = [.. open.Select(s => (s.Run.Value, s.Number))];
            return ValueTask.FromResult<IReadOnlyList<object>>([.. open.Select(Item)]);
        }

        protected override ValueTask DeliverAsync(long sequence, AutomationRunId change, CancellationToken ct)
        {
            var open = topic._panels.For(caller);
            object[] shown = [.. open.Where(s => !_sent.Contains((s.Run.Value, s.Number))).Select(Item)];
            _sent = [.. open.Select(s => (s.Run.Value, s.Number))];
            if (shown.Length > 0)
            {
                Sink.Delta(sequence, new Batch(shown), null);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed record Batch(IReadOnlyList<object> Items) : ILiveDeltaBatch;
}
