using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Live.Topics;

/// <summary>The maintenance and licence state shown by the <c>system</c> topic, and the notices sent to every connection.</summary>
internal sealed class LiveSystemState(SystemInfo info, LiveConnections connections, ILogger<LiveSystemState>? logger = null) : ILiveSystemPublisher
{
    private readonly Lock _lock = new();
    private bool _maintenance;
    private string? _banner;
    private string? _clusterAlert;

    /// <summary>Gets the changes of the state, each with the state after it.</summary>
    public LiveFeed<SystemStateDto> Feed { get; } = new("system", logger);

    public SystemStateDto Current
    {
        get
        {
            lock (_lock)
            {
                return Build();
            }
        }
    }

    public void PublishNotice(NoticeMessage notice) => connections.Broadcast(notice);

    public void SetMaintenance(bool active) => Change(() => _maintenance = active);

    public void SetLicenceBanner(string? banner) => Change(() => _banner = banner);

    public void SetClusterAlert(string? alert) => Change(() => _clusterAlert = alert);

    private SystemStateDto Build() => new(info.NodeId, info.NodeName, info.Version, _maintenance, _banner, _clusterAlert);

    private void Change(Action apply)
    {
        lock (_lock)
        {
            // Under the lock: the states are published in the order they were set. Publishing only queues.
            apply();
            Feed.Publish(Build());
        }
    }
}

/// <summary>The <c>system</c> topic: always available to authenticated users; per-node sequence, so it never resumes.</summary>
internal sealed class SystemTopic(LiveSystemState state) : ILiveTopic
{
    public string Name => "system";

    public PermissionCode? Permission => null;

    public bool OperationRead => true;

    public bool Coalescable => true;

    public int? MaxPerConnection => 1;

    public IReadOnlyList<Type> ItemTypes => [typeof(SystemStateDto)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct) =>
        ValueTask.FromResult<Result<ILiveSubscription>>(Result.Success<ILiveSubscription>(new Subscription(state, sink)));

    private sealed class Subscription(LiveSystemState state, ILiveSink sink) : LiveSubscription<SystemStateDto>(state.Feed, sink)
    {
        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<object>>([state.Current]);

        protected override ValueTask DeliverAsync(long sequence, SystemStateDto change, CancellationToken ct)
        {
            Sink.Delta(sequence, change, "system");
            return ValueTask.CompletedTask;
        }
    }
}
