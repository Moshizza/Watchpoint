using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Pdf;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Storage;

namespace Watchpoint.Reports.Internal.Runs;

/// <summary>What the job of a run answers.</summary>
/// <param name="Run">The run.</param>
/// <param name="Outputs">Its files.</param>
internal sealed record ReportRunResult(Guid Run, IReadOnlyList<ReportOutput> Outputs);

/// <summary>What to make.</summary>
/// <param name="Template">The key of the template.</param>
/// <param name="Parameters">The parameters.</param>
/// <param name="Formats">The formats.</param>
/// <param name="Culture">The language.</param>
/// <param name="TimeZone">The time zone.</param>
internal sealed record RunRequest(string Template, IReadOnlyDictionary<string, JsonElement> Parameters, IReadOnlyList<ReportFormat> Formats, string Culture, string TimeZone);

/// <summary>
/// Makes reports in the background (spec RPT §6.1): one at a time, within one time limit for the queries and the rendering, for its reader with
/// the rights of the moment it is made. The files belong to that reader.
/// </summary>
internal sealed partial class RunService(ReportService reports, ReportExecutor executor, HtmlRenderer html, CsvRenderer csv, XlsxRenderer xlsx, PdfBrowser pdf, ReportAudit audit, ReportQueue queue, RunStore runs,
    IFileStore files, IJobRegistry jobs, IUserDirectory users, IPermissionEvaluator evaluator, TimeProvider time, ReportsNode node, ILogger<RunService> logger)
{
    public const string JobKind = "reports.run";
    public const string FileCategory = "report.output";

    /// <summary>The most rows of a list in CSV and XLSX.</summary>
    public const int MaxRows = 50_000;

    /// <summary>The most rows of a table in HTML.</summary>
    public const int MaxHtmlRows = 5_000;

    /// <summary>The most rows of a table in PDF.</summary>
    public const int MaxPdfRows = 2_000;

    /// <summary>How long files and runs are kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    public async Task<Result<(Guid Run, JobInfo Job)>> StartAsync(RunRequest request, ICurrentUser user, CancellationToken ct)
    {
        // What is wrong with the request is said now, not by the job; the rights are looked at again when the report is made.
        if (request.Formats.Contains(ReportFormat.Pdf) && pdf.Unavailable is { } missing)
        {
            return ReportErrors.PdfUnavailable(missing);
        }

        if (!(await reports.GetAsync(request.Template, user, ct).ConfigureAwait(false)).TryGetValue(out var template, out var error))
        {
            return error;
        }

        if (NodaTime.DateTimeZoneProviders.Tzdb.GetZoneOrNull(request.TimeZone) is not { } zone)
        {
            return ReportErrors.ParameterInvalid("timeZone", "unknown");
        }

        // A relative range is the one of the request: a report asked for before midnight is about that day.
        if (!executor.Resolve(template.Template, request.Parameters, time.GetUtcNow(), zone).TryGetValue(out var parameters, out error)
            || !queue.Enter(user.UserId).TryGetValue(out var place, out error))
        {
            return error;
        }

        var run = new RunRecord
        {
            Id = Guid.CreateVersion7(time.GetUtcNow()),
            Template = request.Template,
            TemplateVersion = template.Version,
            Reader = user.UserId.Value,
            Node = node.Id,
            Parameters = JsonSerializer.Serialize(parameters.ToDictionary(), ReportJson.Default.DictionaryStringJsonElement),
            Culture = ReportTexts.LanguageOf(request.Culture),
            TimeZone = request.TimeZone,
            Status = (short)ReportRunStatus.Queued,
            QueuedAt = time.GetUtcNow(),
        };
        try
        {
            await runs.AddAsync(run, ct).ConfigureAwait(false);
        }
        catch
        {
            place.Dispose();
            throw;
        }

        var reader = new ReportReader(user.UserId, user.WorkstationId, users, evaluator, time);
        return (run.Id, jobs.Start(JobKind, user.UserId, (progress, stop) => RunAsync(run, parameters, [.. request.Formats.Distinct().Order()], reader, place, progress, stop)));
    }

    /// <summary>Makes the report of a schedule that waits in the database; when <paramref name="stop"/> comes first, it waits again.</summary>
    public async Task MakeAsync(RunRecord run, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(run);
        var parameters = JsonSerializer.Deserialize(run.Parameters, ReportJson.Default.DictionaryStringJsonElement)!;
        var formats = JsonSerializer.Deserialize(run.Formats, ReportJson.Default.ListReportFormat)!;
        await RunAsync(run, parameters, [.. formats.Distinct().Order()], new ReportReader(UserId.From(run.Reader), null, users, evaluator, time), queue.EnterScheduled(), NoProgress.Instance, stop).ConfigureAwait(false);
    }

    private async Task<Result<JsonElement?>> RunAsync(RunRecord run, IReadOnlyDictionary<string, JsonElement> parameters, IReadOnlyList<ReportFormat> formats, ReportReader reader,
        ReportQueue.Place place, IJobProgress progress, CancellationToken stop)
    {
        using (place)
        {
            var (outputs, rows, error) = ((List<ReportOutput>?)null, 0L, (Error?)null);
            try
            {
                await place.WaitAsync(stop).ConfigureAwait(false);
                var started = time.GetTimestamp();
                if (!await runs.StartedAsync(run, node.Id, time.GetUtcNow(), stop).ConfigureAwait(false))
                {
                    // Its schedule was deleted while it waited.
                    return ReportErrors.RunNotFound(run.Id);
                }

                progress.Report(5);
                using var clock = new CancellationTokenSource(Timeout, time);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop, clock.Token);
                try
                {
                    if ((await MakeAsync(run, parameters, formats, reader, progress, limit.Token).ConfigureAwait(false)).TryGetValue(out var made, out error))
                    {
                        (outputs, rows) = made;
                        var (names, elapsed) = (string.Join(", ", formats), (long)time.GetElapsedTime(started).TotalMilliseconds);
                        LogRun(run.Template, run.Id, run.Reader, names, elapsed, rows);
                    }
                }
                catch (OperationCanceledException) when (clock.IsCancellationRequested && !stop.IsCancellationRequested)
                {
                    error = ReportErrors.Timeout((int)Timeout.TotalSeconds);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                error = run.Schedule is null ? ReportErrors.Interrupted() : null;
                throw;
            }
            catch (Exception)
            {
                error ??= Error.Internal("The run ended with an exception.");
                throw;
            }
            finally
            {
                if (error is not null)
                {
                    LogFailed(run.Id, error.Code.Value);
                }

                if (outputs is not null || error is not null)
                {
                    await runs.FinishedAsync(run, time.GetUtcNow(), outputs, rows, error?.Code.Value, CancellationToken.None).ConfigureAwait(false);
                }
            }

            return error is not null ? error : JsonSerializer.SerializeToElement(new ReportRunResult(run.Id, outputs!), ReportJson.Default.ReportRunResult);
        }
    }

    private async Task<Result<(List<ReportOutput> Outputs, long Rows)>> MakeAsync(RunRecord run, IReadOnlyDictionary<string, JsonElement> parameters, IReadOnlyList<ReportFormat> formats,
        ReportReader reader, IJobProgress progress, CancellationToken ct)
    {
        if (!(await reports.GetAsync(run.Template, reader, ct).ConfigureAwait(false)).TryGetValue(out var template, out var error)
            || !(await executor.RunAsync(new ReportRequest(template.Template, parameters, run.Culture, run.TimeZone, formats.All(f => f is ReportFormat.Html or ReportFormat.Pdf) ? MaxHtmlRows : MaxRows), reader, ct)
                .ConfigureAwait(false)).TryGetValue(out var data, out error))
        {
            return error;
        }

        progress.Report(50);
        await audit.WriteAsync(template, data, reader, ct).ConfigureAwait(false);
        var sources = string.Join(',', ReportExecutor.SourcesOf(template.Template));
        var byPerson = executor.IsByPerson(template.Template) ? "true" : "false";
        List<ReportOutput> outputs = [];
        foreach (var format in formats)
        {
            // On disk, not in memory: a large report must not take it from the supervision.
            var path = Path.Combine(Path.GetTempPath(), "wp-report-" + Guid.NewGuid().ToString("N"));
            var content = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous });
            await using (content.ConfigureAwait(false))
            {
                if (!(await RenderAsync(format, data, content, ct).ConfigureAwait(false)).TryGetValue(out var made, out error))
                {
                    return error;
                }

                var (extension, type) = made;
                await content.FlushAsync(ct).ConfigureAwait(false);
                content.Position = 0;
                var name = $"{FileNames.Safe(template.Template.Name.Resolve(run.Culture))}-{run.QueuedAt:yyyyMMdd-HHmmss}.{extension}";
                var stored = await files.PutAsync(new NewFile(name, type, FileCategory, reader.UserId, ReportsDbContext.ModuleName, Retention,
                    new Dictionary<string, string> { [OutputPolicy.SourcesKey] = sources, [OutputPolicy.ByPersonKey] = byPerson, ["template"] = run.Template, ["run"] = run.Id.ToString("D") },
                    new FileRef(default, ReportsDbContext.ModuleName, "run", run.Id), Generated: true), content, ct).ConfigureAwait(false);
                if (!stored.TryGetValue(out var file, out error))
                {
                    return error;
                }

                outputs.Add(new ReportOutput(format, file.Id.Value, file.Name, file.Size));
            }

            progress.Report(50 + (50 * outputs.Count / formats.Count));
        }

        return (outputs, data.Data.Values.Sum(d => (long)d.Rows.Count));
    }

    private async Task<Result<(string Extension, string Type)>> RenderAsync(ReportFormat format, ReportData data, Stream output, CancellationToken ct)
    {
        switch (format)
        {
            case ReportFormat.Html:
                await output.WriteAsync(Encoding.UTF8.GetBytes(html.Render(data with { TableRows = MaxHtmlRows }, ct)), ct).ConfigureAwait(false);
                return ("html", "text/html");
            case ReportFormat.Pdf:
                var paper = html.RenderForPaper(data with { TableRows = MaxPdfRows }, ct);
                var printed = await pdf.RenderAsync(paper, output, ct).ConfigureAwait(false);
                return printed.IsSuccess ? ("pdf", "application/pdf") : printed.Error;
            case ReportFormat.Xlsx:
                xlsx.Write(data, output, ct);
                return ("xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
            default:
                return await csv.WriteAsync(data, output, ct).ConfigureAwait(false) == "csv" ? ("csv", "text/csv") : ("zip", "application/zip");
        }
    }

    [LoggerMessage(EventId = 3250, Level = LogLevel.Information, Message = "Report {Template} run {RunId} by {Reader}: {Formats} in {ElapsedMs} ms ({Rows} rows)")]
    private partial void LogRun(string template, Guid runId, Guid reader, string formats, long elapsedMs, long rows);

    [LoggerMessage(EventId = 3251, Level = LogLevel.Warning, Message = "Report run {RunId} failed: {Error}")]
    private partial void LogFailed(Guid runId, string error);
}

/// <summary>Nobody watches the report of a schedule being made.</summary>
internal sealed class NoProgress : IJobProgress
{
    public static readonly NoProgress Instance = new();

    public void Report(int percent, string? messageKey = null)
    {
    }
}

/// <summary>The node that makes the runs.</summary>
/// <param name="Id">Its id.</param>
internal sealed record ReportsNode(Guid Id);

/// <summary>Files of reports are for the person the report was made for, as long as that person may use every source in it (spec RPT §6.1).</summary>
internal sealed class OutputPolicy(ReportExecutor executor) : IFileAccessPolicy
{
    public const string SourcesKey = "sources";

    public const string ByPersonKey = "byPerson";

    public string Category => RunService.FileCategory;

    public ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(false);

    public async ValueTask<bool> CanReadAsync(Files.Contracts.FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(user);
        return file.CreatedBy == user.UserId && file.Metadata.TryGetValue(SourcesKey, out var sources) && file.Metadata.TryGetValue(ByPersonKey, out var byPerson)
            && await user.HasPermissionAsync(PermissionCode.FromTrusted(ReportPermissions.Run), ct).ConfigureAwait(false)
            && await executor.MayUseAsync(sources.Split(',', StringSplitOptions.RemoveEmptyEntries), byPerson != "false", user, ct).ConfigureAwait(false);
    }

    public ValueTask<bool> CanDeleteAsync(Files.Contracts.FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(false);
}
