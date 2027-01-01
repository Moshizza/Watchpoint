using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Health.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Health.Internal.Api;

/// <summary>Live topic <c>health</c> (spec HLT §9): the cluster snapshot, then its deltas every 10 s.</summary>
internal sealed class HealthTopic(HealthLiveState state, HealthService service) : ILiveTopic
{
    /// <summary>The topic name.</summary>
    public const string TopicName = "health";

    public string Name => TopicName;

    public PermissionCode? Permission => PermissionCode.FromTrusted(HealthPermissions.View);

    public bool Coalescable => true;

    public int? MaxPerConnection => 1;

    // In an outage of the database this is the screen that explains it (IDN §6.2).
    public bool OperationRead => true;

    public IReadOnlyList<Type> ItemTypes => [typeof(HealthLiveItem)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct) =>
        ValueTask.FromResult<Result<ILiveSubscription>>(Result.Success<ILiveSubscription>(new Subscription(state, service, user, sink)));

    private sealed class Subscription(HealthLiveState state, HealthService service, ICurrentUser user, ILiveSink sink) : LiveSubscription<HealthDelta>(state.Feed, sink)
    {
        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override async ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            var now = state.Current ?? service.Snapshot();
            return [HealthLiveItem.Of(now with { Items = await LicenceTerm.ForAsync(now.Items, user, ct).ConfigureAwait(false) })];
        }

        protected override async ValueTask DeliverAsync(long sequence, HealthDelta change, CancellationToken ct) =>
            Sink.Delta(sequence, HealthLiveItem.Of(change with { Changed = await LicenceTerm.ForAsync(change.Changed, user, ct).ConfigureAwait(false) }), TopicName);
    }
}
