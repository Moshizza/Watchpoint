using Microsoft.Extensions.Logging;
using Watchpoint.Files.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Storage;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video.Internal.Exports;

/// <summary>
/// Makes the exports of the connections this node runs, one at a time for each connection (spec VID §10). They are in the database: the node that takes a connection over goes
/// on with what its system has begun. Before every step the person is asked for again: who lost the right gets no file.
/// </summary>
internal sealed class ExportWorker(
    ExportStore store, ExportPasswords passwords, ExportChanges changes, ExportAudit audit, VideoRights rights, ICameras cameras, IWorkOwnership ownership, IFileStore files, VideoSettings settings,
    TimeProvider time, ILogger<ExportWorker> logger) : IAsyncDisposable
{
    /// <summary>How often the database and the systems are asked.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    /// <summary>How long an export takes at most, the time it waits included.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromHours(24);

    /// <summary>After this a start that nobody confirmed was lost: longer than a call to a connector takes.</summary>
    public static readonly TimeSpan StartLost = TimeSpan.FromMinutes(1);

    /// <summary>How often a file is fetched, and the pause between.</summary>
    public const int MaxAttempts = 5;
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);

    /// <summary>How long a refusal lasts in a cluster before it ends an export: the nodes read the rights every 2 s.</summary>
    public static readonly TimeSpan Settled = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<Guid, DateTimeOffset> _refused = [];
    private readonly Dictionary<ConnectionId, Work> _working = [];
    private Task? _loop;
    private bool _cleared;

    /// <summary>Starts; the schema must be ready.</summary>
    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        if (!_stop.IsCancellationRequested)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        if (_loop is { } loop)
        {
            await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        foreach (var work in _working.Values)
        {
            await work.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            work.Stop.Dispose();
        }

        _working.Clear();
        _stop.Dispose();
    }

    /// <summary>Looks at every export that did not end.</summary>
    internal async Task RoundAsync(CancellationToken ct)
    {
        var open = await store.OpenAsync(ct).ConfigureAwait(false);
        changes.See(open);
        if (!_cleared)
        {
            await passwords.ClearAsync(open, ct).ConfigureAwait(false);
            _cleared = true;
        }

        foreach (var (connection, work) in _working.Where(w => w.Value.Task.IsCompleted).ToList())
        {
            _working.Remove(connection);
            work.Stop.Dispose();
        }

        foreach (var (connection, work) in _working)
        {
            if (!IsMine(connection) || !open.Any(e => e.Id == work.Export && e.FinishedAt is null))
            {
                // Ended by its person, or another node goes on with it.
                await work.Stop.CancelAsync().ConfigureAwait(false);
            }
        }

        // What needs no system is done by every node: a connection that is stopped or deleted belongs to none.
        List<ExportRecord> left = [];
        foreach (var export in open)
        {
            if (export.FinishedAt is not null)
            {
                await passwords.ForgetAsync(export).ConfigureAwait(false);
            }
            else if (WhyNot(export, _working.Values.Any(w => w.Export == export.Id)) is not { } error)
            {
                _refused.Remove(export.Id);
                if (export.State != CameraExportState.AwaitingApproval)
                {
                    left.Add(export);
                }
            }
            else if (IsSettled(export, error))
            {
                await EndAsync(export, error).ConfigureAwait(false);
                if (_working.Values.FirstOrDefault(w => w.Export == export.Id) is { } work)
                {
                    await work.Stop.CancelAsync().ConfigureAwait(false);
                }
            }
        }

        foreach (var gone in _refused.Keys.Except(open.Where(e => e.FinishedAt is null).Select(e => e.Id)).ToList())
        {
            _refused.Remove(gone);
        }

        foreach (var group in left.GroupBy(e => ConnectionId.From(e.Connection)).Where(g => IsMine(g.Key)))
        {
            if (_working.ContainsKey(group.Key) || open.Any(e => e.Connection == group.Key.Value && e.State == CameraExportState.Starting))
            {
                continue;
            }

            foreach (var export in group.OrderBy(e => e.State == CameraExportState.Waiting))
            {
                if (export.State == CameraExportState.Running || await TakeAsync(export, ct).ConfigureAwait(false))
                {
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    _working[group.Key] = new Work(export.Id, stop, Task.Run(() => WorkAsync(export, stop.Token), CancellationToken.None));
                    break;
                }
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RoundAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // The database may be away for a while: the exports wait in it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                VideoLog.ExportsFailed(logger, ex);
            }

            using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAny(changes.WaitAsync(round.Token), Task.Delay(Every, time, round.Token)).ConfigureAwait(false);
            await round.CancelAsync().ConfigureAwait(false);
        }
    }

    private bool IsMine(ConnectionId connection) => !ownership.IsClustered || ownership.OwnsConnection(connection);

    /// <summary>
    /// Whether an export is ended for a reason. This node may not have read yet that a person just got the right: in a cluster a refusal counts when it lasts, and until then the
    /// export does not begin here.
    /// </summary>
    private bool IsSettled(ExportRecord export, string error)
    {
        if (!ownership.IsClustered || error is not (VideoErrors.ExportRightLost or VideoErrors.ExportApproverRightLost))
        {
            return true;
        }

        _refused.TryAdd(export.Id, time.GetUtcNow());
        return time.GetUtcNow() - _refused[export.Id] >= Settled;
    }

    private string? WhyNot(ExportRecord export, bool working) =>
        !rights.CheckExport(export.Cameras.Select(DeviceId.From), Requester(export), export.From, export.RequestedAt).IsSuccess ? VideoErrors.ExportRightLost
        : time.GetUtcNow() - export.RequestedAt > Longest ? VideoErrors.ExportFailed
        : export.State == CameraExportState.Starting && !working && time.GetUtcNow() - export.StartedAt > StartLost ? VideoErrors.ExportInterrupted
        : export.State == CameraExportState.AwaitingApproval && time.GetUtcNow() - export.RequestedAt > settings.ExportApprovalWindow ? VideoErrors.ExportApprovalExpired
        : export.State == CameraExportState.Waiting && export.Approver is { } approver
            && !rights.MayApprove([.. export.Cameras.Select(DeviceId.From)], new VideoRequester(UserId.From(approver), default, null, string.Empty), export.From, export.RequestedAt) ? VideoErrors.ExportApproverRightLost
        : null;

    /// <summary>Takes one that waits, when its system answers and its person has room.</summary>
    private async Task<bool> TakeAsync(ExportRecord export, CancellationToken ct) =>
        Provider(export) is var (provider, handles)
        && (await provider.GetCapabilitiesAsync(handles[0], ct).ConfigureAwait(false)).IsSuccess
        && await store.ClaimAsync(export, settings.MaxExportsPerUser, time.GetUtcNow(), ct).ConfigureAwait(false);

    private async Task WorkAsync(ExportRecord export, CancellationToken ct)
    {
        try
        {
            if (Provider(export) is not var (provider, handles))
            {
                await EndAsync(export, VideoErrors.ExportFailed).ConfigureAwait(false);
                return;
            }

            if (export.State != CameraExportState.Running && !await BeginAsync(export, provider, handles, ct).ConfigureAwait(false))
            {
                return;
            }

            await FollowAsync(export, provider, new VideoExportHandle(export.Handle!), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Ended, or another node goes on with it.
        }
#pragma warning disable CA1031 // The next round goes on with it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            VideoLog.ExportsFailed(logger, ex);
            await Task.Delay(Pause, time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            changes.Wake();
        }
    }

    private async Task<bool> BeginAsync(ExportRecord export, IVideoProvider provider, IReadOnlyList<Integration.Abstractions.Model.DeviceHandle> handles, CancellationToken ct)
    {
        if (!(await passwords.ReadAsync(export, ct).ConfigureAwait(false)).TryGetValue(out var password, out _))
        {
            await EndAsync(export, VideoErrors.ExportFailed).ConfigureAwait(false);
            return false;
        }

        var begun = await provider.StartExportAsync(new VideoExportRequest(handles, export.From, export.To, export.Format, password), ct).ConfigureAwait(false);
        if (!begun.TryGetValue(out var handle, out var error))
        {
            await EndAsync(export, cameras.Shown(DeviceId.From(export.Cameras[0]), error).Code.Value).ConfigureAwait(false);
            return false;
        }

        // Not to be ended half way: whoever goes on needs the handle.
        var kept = await store.BegunAsync(export.Id, handle.Id, CancellationToken.None).ConfigureAwait(false);
        await passwords.ForgetAsync(export).ConfigureAwait(false);
        export.Handle = handle.Id;
        return kept;
    }

    private async Task FollowAsync(ExportRecord export, IVideoProvider provider, VideoExportHandle handle, CancellationToken ct)
    {
        var shown = export.Progress;
        while (true)
        {
            // Without an answer it goes on: the system may be away for a while, and Longest ends it.
            if ((await provider.GetExportStatusAsync(handle, ct).ConfigureAwait(false)).TryGetValue(out var status, out _))
            {
                if (status.State == VideoExportState.Failed)
                {
                    await EndAsync(export, VideoErrors.ExportFailed).ConfigureAwait(false);
                    return;
                }

                if (status.State == VideoExportState.Ready)
                {
                    if (await FetchAsync(export, provider, handle, status, ct).ConfigureAwait(false))
                    {
                        return;
                    }

                    await Task.Delay(Pause, time, ct).ConfigureAwait(false);
                    continue;
                }

                // 100 is for the file that is there.
                var progress = (int)(Math.Clamp(status.Progress ?? 0, 0, 0.99) * 100);
                if (progress > shown)
                {
                    shown = progress;
                    await store.ProgressAsync(export.Id, progress, ct).ConfigureAwait(false);
                }
            }

            await Task.Delay(Every, time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Stores the file.</summary>
    /// <returns><see langword="false"/> to try again.</returns>
    private async Task<bool> FetchAsync(ExportRecord export, IVideoProvider provider, VideoExportHandle handle, VideoExportStatus status, CancellationToken ct)
    {
        if (export.Attempts >= MaxAttempts)
        {
            await EndAsync(export, VideoErrors.ExportFailed).ConfigureAwait(false);
            return true;
        }

        if (!await store.FetchingAsync(export.Id, ct).ConfigureAwait(false))
        {
            return true;
        }

        export.Attempts++;
        var type = status.ContentType ?? export.Format;
        var file = new NewFile(ExportFiles.NameOf(cameras.NameOf(DeviceId.From(export.Cameras[0])), export, type), type, ExportFiles.Category, UserId.From(export.Requester), ExportFiles.Module, ExportFiles.Retention,
            new Dictionary<string, string> { [ExportFiles.ExportKey] = export.Id.ToString("D") }, Generated: true);
        Result<Files.Contracts.FileInfo> stored;
        try
        {
            await using var content = new ExportContent(provider, handle, status.Bytes);
            stored = await files.PutAsync(file, content, ct).ConfigureAwait(false);
        }
        catch (ExportReadException ex)
        {
            stored = ex.Error;
        }

        if (!stored.TryGetValue(out var kept, out var error))
        {
            if (export.Attempts < MaxAttempts && error.Kind == ErrorKind.Unavailable)
            {
                return false;
            }

            // Why a file was not taken (too large, no space) is for the person; what the connector said is not.
            await EndAsync(export, error.Code.Value.StartsWith("files.", StringComparison.Ordinal) ? error.Code.Value : VideoErrors.ExportFailed).ConfigureAwait(false);
            return true;
        }

        var handed = false;
        try
        {
            // The right may have gone while the file came.
            if (WhyNot(export, true) is { } lost)
            {
                await EndAsync(export, lost).ConfigureAwait(false);
                return true;
            }

            // First the trail, which says what the file was, then the file.
            await audit.ReadyAsync(export, kept).ConfigureAwait(false);
            handed = await store.ReadyAsync(export.Id, kept, time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (!handed)
            {
                await files.DeleteAsync(kept.Id, "the export ended without it", CancellationToken.None).ConfigureAwait(false);
            }
        }

        if (handed)
        {
            VideoLog.ExportReady(logger, export.Id, export.Cameras.Length, kept.Size);
        }

        return true;
    }

    private async Task EndAsync(ExportRecord export, string error)
    {
        if (await store.EndAsync(export.Id, CameraExportState.Failed, error, time.GetUtcNow(), CancellationToken.None, error == VideoErrors.ExportApprovalExpired ? CameraExportState.AwaitingApproval : null).ConfigureAwait(false))
        {
            VideoLog.ExportEnded(logger, export.Id, error);
            await audit.EndedAsync(export, "video.exportFailed", error).ConfigureAwait(false);
        }

        await passwords.ForgetAsync(export).ConfigureAwait(false);
        changes.Wake();
    }

    private (IVideoProvider Provider, IReadOnlyList<Integration.Abstractions.Model.DeviceHandle> Handles)? Provider(ExportRecord export)
    {
        List<CameraProvider> found = [];
        foreach (var camera in export.Cameras)
        {
            // A camera that was moved to another connection is not what was asked for.
            if (!cameras.Find(DeviceId.From(camera)).TryGetValue(out var one, out _) || one.Connection.Value != export.Connection)
            {
                return null;
            }

            found.Add(one);
        }

        return (found[0].Provider, [.. found.Select(f => f.Handle)]);
    }

    private static VideoRequester Requester(ExportRecord export) =>
        new(UserId.From(export.Requester), default, Enum.TryParse<ClientKind>(export.Client, out var client) ? client : null, string.Empty);

    private sealed record Work(Guid Export, CancellationTokenSource Stop, Task Task);
}
