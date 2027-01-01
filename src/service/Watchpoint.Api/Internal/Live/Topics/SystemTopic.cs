using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Live.Topics;

/// <summary>The state with the licence banner, and the permission one must hold to see that; <see langword="null"/> = everybody.</summary>
internal sealed record SystemShown(SystemStateDto State, PermissionCode? BannerOnly)
{
    public async ValueTask<SystemStateDto> ForAsync(ICurrentUser user, CancellationToken ct) =>
        State.LicenceBanner is null || BannerOnly is not { } only || await user.HasPermissionAsync(only, ct).ConfigureAwait(false)
            ? State
            : State with { LicenceBanner = null, LicenceUntil = null };
}

/// <summary>The maintenance and licence state shown by the <c>system</c> topic, and the notices sent to every connection.</summary>
internal sealed class LiveSystemState(SystemInfo info, LiveConnections connections, ILogger<LiveSystemState>? logger = null) : ILiveSystemPublisher
{
    private readonly Lock _lock = new();
    private bool _maintenance;
    private (string? Code, DateTimeOffset? Until, PermissionCode? Only) _banner;
    private string? _clusterAlert;

    /// <summary>Gets the changes of the state, each with the state after it.</summary>
    public LiveFeed<SystemShown> Feed { get; } = new("system", logger);

    public SystemShown Current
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

    public void SetLicenceBanner(string? banner, DateTimeOffset? until = null, PermissionCode? only = null) => Change(() => _banner = (banner, until, only));

    public void SetClusterAlert(string? alert) => Change(() => _clusterAlert = alert);

    private SystemShown Build() =>
        new(new SystemStateDto(info.NodeId, info.NodeName, info.Version, _maintenance, _banner.Code, _clusterAlert, _banner.Until), _banner.Only);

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
        ValueTask.FromResult<Result<ILiveSubscription>>(Result.Success<ILiveSubscription>(new Subscription(state, user, sink)));

    private sealed class Subscription(LiveSystemState state, ICurrentUser user, ILiveSink sink) : LiveSubscription<SystemShown>(state.Feed, sink)
    {
        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override async ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct) => [await state.Current.ForAsync(user, ct).ConfigureAwait(false)];

        protected override async ValueTask DeliverAsync(long sequence, SystemShown change, CancellationToken ct) =>
            Sink.Delta(sequence, await change.ForAsync(user, ct).ConfigureAwait(false), "system");
    }
}
