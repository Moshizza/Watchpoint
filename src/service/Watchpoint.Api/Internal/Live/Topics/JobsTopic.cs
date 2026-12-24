using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Live.Topics;

/// <summary>
/// The <c>jobs</c> topic (spec API §8.5): filter <c>{ "ids": [...] }</c>; the user's own jobs (an administrator sees every job);
/// deltas on every progress or status change. Per-node sequence: no resume.
/// </summary>
internal sealed class JobsTopic : ILiveTopic, IDisposable
{
    public const int MaxIds = 200;

    private readonly IJobRegistry _jobs;
    private readonly LiveFeed<Guid> _feed;
    private readonly IDisposable _observation;

    public JobsTopic(IJobRegistry registry, ILogger<JobsTopic>? logger = null)
    {
        _jobs = registry;
        _feed = new LiveFeed<Guid>(Name, logger);
        _observation = registry.Observe(job => _feed.Publish(job.Id));
    }

    public void Dispose() => _observation.Dispose();

    public string Name => "jobs";

    public PermissionCode? Permission => null;

    public bool Coalescable => true;

    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(JobStatusDto)];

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

    /// <summary>
    /// A change names the job, and its state is read when the delta is sent: the registry announces a change after leaving the
    /// lock of the job, so the last announcement may hold an older state than the job.
    /// </summary>
    private sealed class Subscription(JobsTopic topic, ICurrentUser user, HashSet<Guid> initial, ILiveSink sink) : LiveSubscription<Guid>(topic._feed, sink)
    {
        private HashSet<Guid> _ids = initial;

        public override async ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var ids = ParseIds(filter, out var error);
            if (error is not null)
            {
                return error;
            }

            await RestartAsync("filterInvalidated", () => _ids = ids!, ct).ConfigureAwait(false);
            return Result.Success();
        }

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<object>>([.. _ids.Select(topic._jobs.Find).OfType<JobInfo>().Where(Visible).Select(j => (object)ToDto(j))]);

        protected override ValueTask DeliverAsync(long sequence, Guid change, CancellationToken ct)
        {
            if (_ids.Contains(change) && topic._jobs.Find(change) is { } job && Visible(job))
            {
                Sink.Delta(sequence, ToDto(job), job.Id.ToString("N"));
            }

            return ValueTask.CompletedTask;
        }

        private bool Visible(JobInfo job) => user.IsAdministrator || job.Owner == user.UserId;
    }
}
