using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Live.Topics;

/// <summary>The maintenance and licence state shown by the <c>system</c> topic, and the notices sent to every connection.</summary>
internal sealed class LiveSystemState(SystemInfo info, LiveConnections connections) : ILiveSystemPublisher
{
    private readonly Lock _lock = new();
    private readonly List<Action<long, SystemStateDto>> _observers = [];
    private bool _maintenance;
    private string? _banner;
    private long _sequence;

    public (long Sequence, SystemStateDto State) Current()
    {
        lock (_lock)
        {
            return (_sequence, Build());
        }
    }

    public IDisposable Observe(Action<long, SystemStateDto> observer)
    {
        lock (_lock)
        {
            _observers.Add(observer);
        }

        return new Observation(() =>
        {
            lock (_lock)
            {
                _observers.Remove(observer);
            }
        });
    }

    public void PublishNotice(NoticeMessage notice) => connections.Broadcast(notice);

    public void SetMaintenance(bool active) => Change(() => _maintenance = active);

    public void SetLicenceBanner(string? banner) => Change(() => _banner = banner);

    private SystemStateDto Build() => new(info.NodeId, info.NodeName, info.Version, _maintenance, _banner);

    private void Change(Action apply)
    {
        long sequence;
        SystemStateDto state;
        Action<long, SystemStateDto>[] observers;
        lock (_lock)
        {
            apply();
            sequence = ++_sequence;
            state = Build();
            observers = [.. _observers];
        }

        foreach (var observer in observers)
        {
            observer(sequence, state);
        }
    }

    private sealed class Observation(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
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

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct) =>
        ValueTask.FromResult<Result<ILiveSubscription>>(Result.Success<ILiveSubscription>(new Subscription(state, sink)));

    private sealed class Subscription(LiveSystemState state, ILiveSink sink) : ILiveSubscription
    {
        private IDisposable? _observation;

        public ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            _observation = state.Observe((sequence, dto) => sink.Delta(sequence, dto, "system"));
            var (sequence, current) = state.Current();
            sink.SendSnapshot(sequence, [current]);
            return ValueTask.FromResult(new SubscribeOutcome(false, sequence));
        }

        public ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        public ValueTask ResyncAsync(string reason, CancellationToken ct)
        {
            sink.Resync(reason);
            var (sequence, current) = state.Current();
            sink.SendSnapshot(sequence, [current]);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _observation?.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
