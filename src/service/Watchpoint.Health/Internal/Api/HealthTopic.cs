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

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct) =>
        ValueTask.FromResult<Result<ILiveSubscription>>(Result.Success<ILiveSubscription>(new Subscription(state, service, sink)));

    private sealed class Subscription(HealthLiveState state, HealthService service, ILiveSink sink) : ILiveSubscription
    {
        private IDisposable? _observation;

        public ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            _observation = state.Observe((sequence, delta) => sink.Delta(sequence, delta, TopicName));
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
            _observation?.Dispose();
            return ValueTask.CompletedTask;
        }

        private long SendSnapshot()
        {
            var (sequence, snapshot) = state.Current();
            sink.SendSnapshot(sequence, [snapshot ?? service.Snapshot()]);
            return sequence;
        }
    }
}
