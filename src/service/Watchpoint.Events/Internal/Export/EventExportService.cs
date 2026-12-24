using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Events.Internal.Export;

/// <summary>A file ready for download.</summary>
/// <param name="Stream">The content.</param>
/// <param name="ContentType">The media type.</param>
/// <param name="Name">The file name.</param>
internal sealed record ExportFile(Stream Stream, string ContentType, string Name);

/// <summary>Runs export jobs and keeps the files for one hour (spec EVT §9, milestone M2: no file service yet).</summary>
internal sealed class EventExportService(EventExporter exporter, IJobRegistry jobs, TimeProvider time, ILogger<EventExportService> logger, string directory)
{
    /// <summary>The time an export file stays available.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    /// <summary>Starts an export job.</summary>
    /// <param name="owner">The user who started it.</param>
    /// <param name="query">The query with the caller's permissions.</param>
    /// <param name="format">The format.</param>
    /// <param name="language">The language of the titles (the exporting user's).</param>
    /// <returns>The job.</returns>
    public JobInfo Start(UserId owner, Contracts.EventQuery query, ExportFormat format, string language)
    {
        Directory.CreateDirectory(directory);
        Sweep();
        JobInfo? started = null;
        started = jobs.Start("events.export", owner, async (progress, ct) =>
        {
            var jobId = started?.Id ?? Guid.Empty;
            var extension = format == ExportFormat.Csv ? "csv" : "xlsx";
            var path = Path.Combine(directory, $"{Guid.NewGuid():N}.{extension}");
            Result<int> rows;
            var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using (file.ConfigureAwait(false))
            {
                rows = await exporter.ExportAsync(query, format, file, language, ct).ConfigureAwait(false);
            }

            if (!rows.TryGetValue(out var count, out var error))
            {
                File.Delete(path);
                return error;
            }

            progress.Report(100);
            EventsLog.ExportCompleted(logger, jobId, count);
            var name = "events-" + query.From.UtcDateTime.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + "." + extension;
            Result<JsonElement?> result = JsonSerializer.SerializeToElement(new { file = Path.GetFileName(path), name, rows = count, format = extension, expiresAt = time.GetUtcNow() + Retention });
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
        var job = jobs.Find(jobId);
        if (job is not { Status: JobStatus.Succeeded, Result: { } result } || job.Owner != user || job.Kind != "events.export"
            || job.FinishedAt is not { } finished || time.GetUtcNow() - finished > Retention)
        {
            return null;
        }

        var file = Path.GetFileName(result.GetProperty("file").GetString());
        var path = Path.Combine(directory, file!);
        if (!File.Exists(path))
        {
            return null;
        }

        var csv = file!.EndsWith(".csv", StringComparison.Ordinal);
        return new ExportFile(
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read),
            csv ? "text/csv; charset=utf-8" : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            result.GetProperty("name").GetString()!);
    }

    private void Sweep()
    {
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if (time.GetUtcNow() - new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) > Retention)
            {
                File.Delete(path);
            }
        }
    }
}
