using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Internal.Publish;

/// <summary>
/// Settles publishes whose node stopped in between (spec CFG §7.1, #555). A draft is <c>Publishing</c> only while its node holds the publish lock, which ends with the
/// node's connection; so a draft found that way by whoever holds the lock is nobody's work any more. Its version exists: what follows a commit is made up
/// for. It does not: a scheduled publish is tried again, any other draft is open again and says so. The hidden draft of a quick edit, which nobody would find
/// open, is discarded, or waits for its approval again when it had one. The same for drafts that are <c>Failed</c>, which no publish makes any more (#899).
/// </summary>
internal sealed class PublishRecovery(
    IDraftRepository drafts, DraftService service, IPublishStore store, PublishOrchestrator orchestrator, DraftPublisher publisher, IApprovalPolicy approval,
    TimeProvider time, ILogger<PublishRecovery> logger)
{
    /// <summary>Scheduled publishes to try again; kept until that has worked.</summary>
    private readonly HashSet<DraftId> _again = [];

    /// <summary>One round. Not to be called twice at once.</summary>
    /// <param name="ct">Cancels the round.</param>
    /// <returns>A task.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        // Most rounds end here, without touching the lock.
        if ((await LeftAsync(ct).ConfigureAwait(false)).Count > 0)
        {
            await SettleAsync(ct).ConfigureAwait(false);
        }

        foreach (var id in _again.ToList())
        {
            // With all its checks, as at its time; the draft is Scheduled, so whoever is first publishes it.
            await EachAsync(id, async () =>
            {
                await publisher.FireAsync(id, ct).ConfigureAwait(false);
                _again.Remove(id);
            }, ct).ConfigureAwait(false);
        }
    }

    private async Task<List<Draft>> LeftAsync(CancellationToken ct) =>
        [.. await drafts.ListByStatusAsync(DraftStatus.Publishing, ct).ConfigureAwait(false), .. await drafts.ListByStatusAsync(DraftStatus.Failed, ct).ConfigureAwait(false)];

    private async Task SettleAsync(CancellationToken ct)
    {
        await using var held = await store.TryBeginAsync(ct).ConfigureAwait(false);
        if (held is null)
        {
            return; // somebody publishes: the next round
        }

        // Read under the lock: what was Publishing before may just have ended.
        foreach (var draft in await LeftAsync(ct).ConfigureAwait(false))
        {
            await EachAsync(draft.Id, () => SettleAsync(draft, ct), ct).ConfigureAwait(false);
        }
    }

    private async Task SettleAsync(Draft draft, CancellationToken ct)
    {
        if (await store.OfDraftAsync(draft.Id, ct).ConfigureAwait(false) is { } record)
        {
            await orchestrator.ResumeAsync(draft, record, ct).ConfigureAwait(false);
            ConfigurationLog.InterruptedFinished(logger, draft.Id.Value, record.Version.Version);
            return;
        }

        if (draft.Status == DraftStatus.Failed)
        {
            // From before #899, when a publish that failed left its draft behind.
            if (await service.ReopenUnpublishedAsync(await AskedForAsync(draft, ct).ConfigureAwait(false),
                    [.. draft.Problems.Select(p => p with { Severity = ProblemSeverity.Warning })], ct).ConfigureAwait(false) is { } again)
            {
                ConfigurationLog.FailedReopened(logger, draft.Id.Value, again.Status);
            }

            return;
        }

        if (draft.PublishAt is not null)
        {
            var scheduled = draft with { Status = DraftStatus.Scheduled, UpdatedAt = time.GetUtcNow(), Version = draft.Version + 1 };
            if (await drafts.TryReplaceAsync(scheduled, draft.Version, null, ct).ConfigureAwait(false))
            {
                ConfigurationLog.InterruptedReopened(logger, draft.Id.Value, scheduled.Status);
                _again.Add(draft.Id);
            }

            return;
        }

        var interrupted = new Problem(ProblemSeverity.Warning, ConfigurationErrors.PublishInterrupted, new Dictionary<string, object?>(), null, null, []);
        if (await service.ReopenUnpublishedAsync(draft, [.. draft.Problems, interrupted], ct).ConfigureAwait(false) is { } open)
        {
            ConfigurationLog.InterruptedReopened(logger, draft.Id.Value, open.Status);
        }
    }

    /// <summary>A quick edit that failed has lost who approved it. Of a type that needs an approval it had one, so its approvers see it again.</summary>
    private async Task<Draft> AskedForAsync(Draft failed, CancellationToken ct) =>
        await drafts.IsHiddenAsync(failed.Id, ct).ConfigureAwait(false) && approval.RequiresApproval([.. failed.Entries.Select(e => e.Ref.Type).Distinct(StringComparer.Ordinal)])
            ? failed with { PublishAt = null, Approval = new ApprovalInfo(failed.Owner, failed.UpdatedAt) { ApprovedBy = failed.Owner } }
            : failed with { PublishAt = null };

    /// <summary>One draft that fails is logged and left for the next round; it does not hold up the others.</summary>
    private async Task EachAsync(DraftId id, Func<Task> settle, CancellationToken ct)
    {
        try
        {
            await settle().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ConfigurationLog.RecoveryOfDraftFailed(logger, ex, id.Value);
        }
    }
}

/// <summary>Runs <see cref="PublishRecovery"/> at the start and then every minute: the node that stopped may never come back.</summary>
internal sealed class PublishRecoveryService(PublishRecovery recovery, TimeProvider time, ILogger<PublishRecoveryService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The modules are loaded: they can take changes over now.</summary>
    public void Start() => _ready.TrySetResult();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _ready.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            try
            {
                await recovery.RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                ConfigurationLog.RecoveryFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
