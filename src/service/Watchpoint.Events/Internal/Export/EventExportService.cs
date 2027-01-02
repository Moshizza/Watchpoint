using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Events.Internal.Privacy;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Events.Internal.Export;
/// <summary>Runs export jobs and keeps the files for one hour (spec EVT §9, milestone M2: no file service yet).</summary>
internal sealed class EventExportService(EventExporter exporter, IJobRegistry jobs, TimeProvider time, ILogger<EventExportService> logger, ExportFiles files,
    EventAccessAudit audit)
{
    /// <summary>Starts an export job.</summary>
    /// <param name="owner">The user who started it.</param>
    /// <param name="query">The query with the caller's permissions.</param>
    /// <param name="format">The format.</param>
    /// <param name="language">The language of the titles (the exporting user's).</param>
    /// <returns>The job.</returns>
    public JobInfo Start(UserId owner, Contracts.EventQuery query, ExportFormat format, string language)
    {
        // The job goes on when the request is over, and with it from where it came.
        var actor = audit.ActorOf(owner);
        JobInfo? started = null;
        started = jobs.Start("events.export", owner, async (progress, ct) =>
        {
            var jobId = started?.Id ?? Guid.Empty;
            var extension = format == ExportFormat.Csv ? "csv" : "xlsx";
            Result<int> rows;
            var file = files.Create(extension);
            var path = file.Name;
            int count;
            var recorded = false;
            try
            {
                await using (file.ConfigureAwait(false))
                {
                    rows = await exporter.ExportAsync(query, format, file, language, ct).ConfigureAwait(false);
                }

                recorded = true;
                if (!rows.TryGetValue(out count, out var error))
                {
                    await audit.ExportedAsync(actor, query, extension, null, error.Code.Value).ConfigureAwait(false);
                    File.Delete(path);
                    return error;
                }

                await audit.ExportedAsync(actor, query, extension, count, null).ConfigureAwait(false);
            }
            catch
            {
                File.Delete(path);
                if (!recorded)
                {
                    await audit.ExportedAsync(actor, query, extension, null, "failed").ConfigureAwait(false);
                }

                throw;
            }

            progress.Report(100);
            EventsLog.ExportCompleted(logger, jobId, count);
            var name = "events-" + query.From.UtcDateTime.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + "." + extension;
            Result<JsonElement?> result = JsonSerializer.SerializeToElement(new { file = Path.GetFileName(path), name, rows = count, format = extension, expiresAt = time.GetUtcNow() + ExportFiles.Retention });
            return result;
        });
        return started;
    }

    /// <summary>Opens the file of a finished job of the given owner.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="user">The requesting user.</param>
    /// <returns>The file, or <see langword="null"/> when the job is unknown, not finished, not the user's or expired.</returns>
    public ExportFile? Open(Guid jobId, UserId user)
    {
        return files.Open(jobs.Find(jobId), "events.export", user);
    }
}
