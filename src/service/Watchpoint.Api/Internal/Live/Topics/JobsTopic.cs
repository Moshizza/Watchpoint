using System.Collections.Concurrent;
using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Live.Topics;

/// <summary>
/// The <c>jobs</c> topic (spec API §8.5): filter <c>{ "ids": [...] }</c>; the user's own jobs (an administrator sees every job);
/// deltas on every progress or status change. Per-node sequence: no resume.
/// </summary>
internal sealed class JobsTopic(IJobRegistry registry) : ILiveTopic
{
    private readonly IJobRegistry _jobs = registry;

    public const int MaxIds = 200;

    private long _sequence;

    public string Name => "jobs";

    public PermissionCode? Permission => null;

    public bool Coalescable => true;

    public int? MaxPerConnection => null;

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        var ids = ParseIds(filter, out var error);
        return ValueTask.FromResult(error is null
            ? Result.Success<ILiveSubscription>(new Subscription(this, user, ids!, sink))
            : (Result<ILiveSubscription>)error);
    }

    internal static JobStatusDto ToDto(JobInfo job) => new(job.Id, job.Kind, job.Status.ToString().ToLowerInvariant(), job.Progress, job.ProgressMessageKey, job.Error?.Code.Value, job.FinishedAt);

    private static HashSet<Guid>? ParseIds(JsonElement filter, out Error? error)
    {
        error = null;
        var ids = new HashSet<Guid>();
        if (filter.TryGetProperty("ids", out var array) && array.ValueKind == JsonValueKind.Array && array.GetArrayLength() <= MaxIds)
        {
            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.String && Guid.TryParse(element.GetString(), out var id))
                {
                    ids.Add(id);
                    continue;
                }

                error = ApiErrors.LiveFilterInvalid([FieldError.Create("/ids", CommonErrorCodes.ValueInvalidFormat)]);
                return null;
            }

            return ids;
        }

        error = ApiErrors.LiveFilterInvalid([FieldError.Create("/ids", array.ValueKind == JsonValueKind.Array ? CommonErrorCodes.ValueOutOfRange : CommonErrorCodes.ValueRequired)]);
        return null;
    }

    private sealed class Subscription(JobsTopic topic, ICurrentUser user, HashSet<Guid> initial, ILiveSink sink) : ILiveSubscription
    {
        private readonly ConcurrentDictionary<Guid, byte> _ids = new(initial.Select(i => new KeyValuePair<Guid, byte>(i, 0)));
        private IDisposable? _observation;

        public ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            _observation = topic._jobs.Observe(OnChange);
            var sequence = SendSnapshot();
            return ValueTask.FromResult(new SubscribeOutcome(false, sequence));
        }

        public ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var ids = ParseIds(filter, out var error);
            if (error is not null)
            {
                return ValueTask.FromResult<Result>(error);
            }

            _ids.Clear();
            foreach (var id in ids!)
            {
                _ids[id] = 0;
            }

            sink.Resync("filterInvalidated");
            SendSnapshot();
            return ValueTask.FromResult(Result.Success());
        }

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
            var sequence = Interlocked.Read(ref topic._sequence);
            var items = _ids.Keys.Select(topic._jobs.Find).OfType<JobInfo>().Where(Visible).Select(j => (object)ToDto(j)).ToList();
            sink.SendSnapshot(sequence, items);
            return sequence;
        }

        private bool Visible(JobInfo job) => user.IsAdministrator || job.Owner == user.UserId;

        private void OnChange(JobInfo job)
        {
            if (_ids.ContainsKey(job.Id) && Visible(job))
            {
                sink.Delta(Interlocked.Increment(ref topic._sequence), ToDto(job), job.Id.ToString("N"));
            }
        }
    }
}
