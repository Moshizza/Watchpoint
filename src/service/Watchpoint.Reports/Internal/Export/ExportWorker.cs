using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NodaTime;
using Watchpoint.Audit.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Time;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Runs;
using Watchpoint.Reports.Internal.Schedules;
using Watchpoint.Reports.Internal.Storage;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Reports.Internal.Export;

/// <summary>
/// Writes the reports of the schedules into the export folders (spec RPT §8.6), on the node that holds the lease <c>reports.export</c>. It is apart from
/// the making and the messages, and each folder has a queue of its own: one that does not work holds nothing else up.
/// </summary>
internal sealed partial class ExportWorker(ILeaseGate gate, RunStore runs, ScheduleStore schedules, ReportDelivery delivery, ExportFolders folders, IFileStore files, IAuditSink audit, TimeProvider time,
    ILogger<ExportWorker> logger) : IAsyncDisposable
{
    public const string LeaseName = "reports.export";

    /// <summary>How often the database is asked: another node may have made a report.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    /// <summary>How long a folder that does not work is left alone.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(5);

    /// <summary>Neither the folder nor the report is at fault: tried again.</summary>
    private const string Later = "";

    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, Task> _busy = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _next = new(StringComparer.OrdinalIgnoreCase);
    private Task? _loop;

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

        _stop.Dispose();
    }

    /// <summary>Begins what waits in each folder that is neither busy nor left alone.</summary>
    internal async Task RoundAsync(CancellationToken ct)
    {
        foreach (var waiting in (await WaitingAsync(ct).ConfigureAwait(false)).GroupBy(w => w.Schedule?.Document.Export?.Folder ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            var folder = waiting.Key;
            if ((!_busy.TryGetValue(folder, out var busy) || busy.IsCompleted) && _next.GetValueOrDefault(folder) <= time.GetUtcNow())
            {
                _busy[folder] = Task.Run(() => FolderAsync(folder, [.. waiting], ct), CancellationToken.None);
            }
        }
    }

    /// <summary>What was begun is over.</summary>
    internal Task IdleAsync() => Task.WhenAll(_busy.Values);

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var lost = await gate.WaitUntilHeldAsync(LeaseName, ct).ConfigureAwait(false);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lost);
                try
                {
                    while (true)
                    {
                        await RoundAsync(either.Token).ConfigureAwait(false);
                        await Task.Delay(Interval, time, either.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    await either.CancelAsync().ConfigureAwait(false);
                    await IdleAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // The node stops, or the lease is lost: wait for it again.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogFailed(ex);
                await Task.Delay(Interval, time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task<List<(RunRecord Run, Schedule? Schedule)>> WaitingAsync(CancellationToken ct)
    {
        List<(RunRecord, Schedule?)> waiting = [];
        foreach (var run in await runs.ToExportAsync(ct).ConfigureAwait(false))
        {
            waiting.Add((run, await schedules.FindAsync(run.Schedule!.Value, ct).ConfigureAwait(false)));
        }

        return waiting;
    }

    private async Task FolderAsync(string folder, List<(RunRecord Run, Schedule? Schedule)> waiting, CancellationToken ct)
    {
        try
        {
            string? broken = null;
            foreach (var (run, schedule) in waiting)
            {
                // Once the folder has refused one, the others are not tried, but their owners hear of it too.
                var problem = schedule is null ? null : broken ?? await TryAsync(run, schedule, ct).ConfigureAwait(false);
                if (problem is not null)
                {
                    broken = IsOfFolder(problem) ? problem : null;
                    if (broken is not null || problem == Later)
                    {
                        _next[folder] = time.GetUtcNow() + Pause;
                    }

                    if (problem != Later)
                    {
                        await schedules.FailedAsync(schedule!.Id, problem, ct).ConfigureAwait(false);
                    }
                }

                var over = run.FinishedAt < time.GetUtcNow() - ReportDelivery.GiveUp;
                if (over && problem == Later)
                {
                    await schedules.FailedAsync(schedule!.Id, ReportErrors.ExportFailedCode, ct).ConfigureAwait(false);
                }

                if (over || problem is null || (broken is null && problem != Later))
                {
                    await runs.ExportedAsync(run.Id, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Another node goes on.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogFailed(ex);
        }
    }

    /// <summary>What fails for another reason than the folder does not keep the others back.</summary>
    private async Task<string?> TryAsync(RunRecord run, Schedule schedule, CancellationToken ct)
    {
        try
        {
            return await ExportAsync(run, schedule, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            LogFailed(ex);
            return Later;
        }
    }

    private static bool IsOfFolder(string problem) => problem.StartsWith("reports.export.", StringComparison.Ordinal);

    /// <returns>Why the report is not in the folder; <see langword="null"/> when it is, or when there is none.</returns>
    private async Task<string?> ExportAsync(RunRecord run, Schedule schedule, CancellationToken ct)
    {
        // A report that failed is told by the delivery.
        if (schedule.Document.Export is not { } export || (ReportRunStatus)run.Status != ReportRunStatus.Succeeded)
        {
            return null;
        }

        // Who took the schedule over since has not asked for this one; the rights may have changed since it was made.
        var made = await delivery.MadeAsync(run, ct).ConfigureAwait(false);
        if (schedule.Owner.Value != run.Reader || made.Count == 0 || !await delivery.MayAsync(schedule, ct).ConfigureAwait(false))
        {
            return ReportErrors.OwnerRights().Code.Value;
        }

        if (made.Any(delivery.StaysInside))
        {
            return ReportErrors.PersonalDataExternal().Code.Value;
        }

        var at = Instant.FromDateTimeOffset(run.ScheduledAt ?? run.QueuedAt).InZone(DateTimeZoneProviders.Tzdb[run.TimeZone]).ToDateTimeUnspecified();
        var name = ExportNames.Of(export.Pattern, schedule.Document.Name, run.Template, at);
        var (prepared, problem) = await folders.PrepareAsync(export.Folder, [.. made.Select(f => new ExportFile(name, Path.GetExtension(f.Name), c => OpenAsync(f, c)))], ct).ConfigureAwait(false);
        if (prepared is not { Count: > 0 })
        {
            // Nothing to give a name: a node that stopped had written them all.
            return problem ?? await SolvedAsync(schedule, ct).ConfigureAwait(false);
        }

        try
        {
            // In the audit trail before anybody can open them.
            var details = JsonSerializer.SerializeToElement(new ReportSentDetails(schedule.Owner.Value, run.Id, run.Template, [.. prepared.Select(p => p.Name + p.Extension)], export.Folder), ReportJson.Default.ReportSentDetails);
            await audit.WriteAsync(new AuditRecord(new AuditAction("reports.exported"), AuditOutcome.Success, AuditActor.System("reports"),
                [new AuditObjectRef("reports.schedule", schedule.Id, schedule.Document.Name)], null, details, AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        }
        catch
        {
            await folders.DiscardAsync(export.Folder, prepared, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        (var names, problem) = await folders.CommitAsync(export.Folder, prepared, ct).ConfigureAwait(false);
        if (names is null)
        {
            return problem;
        }

        foreach (var written in names)
        {
            if (Path.GetFileNameWithoutExtension(written) == name)
            {
                LogExported(schedule.Id, written, export.Folder);
            }
            else
            {
                LogRenamed(schedule.Id, written, export.Folder, name);
            }
        }

        return await SolvedAsync(schedule, ct).ConfigureAwait(false);
    }

    private async Task<string?> SolvedAsync(Schedule schedule, CancellationToken ct)
    {
        await schedules.SolvedAsync(schedule.Id, ReportErrors.ExportCodes, ct).ConfigureAwait(false);
        return null;
    }

    private async Task<Stream> OpenAsync(FileInfo file, CancellationToken ct) =>
        (await files.OpenAsync(file.Id, null, ct).ConfigureAwait(false)).TryGetValue(out var content, out var error) ? content.Stream : throw new InvalidOperationException(error.Code.Value);

    [LoggerMessage(EventId = 3283, Level = LogLevel.Information, Message = "Schedule {Schedule}: {File} written to the export folder {Folder}")]
    private partial void LogExported(Guid schedule, string file, string folder);

    [LoggerMessage(EventId = 3284, Level = LogLevel.Warning, Message = "Schedule {Schedule}: written as {File} to the export folder {Folder}, because another file has the name {Name}")]
    private partial void LogRenamed(Guid schedule, string file, string folder, string name);

    [LoggerMessage(EventId = 3285, Level = LogLevel.Error, Message = "The reports for the export folders could not be written; trying again")]
    private partial void LogFailed(Exception exception);
}

/// <summary>Looks at the export folders of this node every five minutes, for the health of the system.</summary>
internal sealed partial class ExportCheck(ExportFolders folders, ScheduleStore schedules, TimeProvider time, ILogger<ExportCheck> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Starts; the schema must be ready. A look before that would fail and say nothing until the next one.</summary>
    public void Start() => _ready.TrySetResult();

    internal async Task CheckAsync(CancellationToken ct) =>
        await folders.CheckAsync((await schedules.ListAsync(null, ct).ConfigureAwait(false)).Where(s => s.Enabled).Select(s => s.Document.Export?.Folder).OfType<string>(), ct).ConfigureAwait(false);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _ready.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
        while (true)
        {
            try
            {
                await CheckAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                LogFailed(ex);
            }

            await Task.Delay(Interval, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(EventId = 3286, Level = LogLevel.Warning, Message = "The export folders could not be looked at; trying again")]
    private partial void LogFailed(Exception exception);
}
