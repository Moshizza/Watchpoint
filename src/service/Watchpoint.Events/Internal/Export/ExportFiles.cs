using Microsoft.Extensions.Hosting;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Events.Internal.Export;

/// <summary>A file ready for download.</summary>
/// <param name="Stream">The content.</param>
/// <param name="ContentType">The media type.</param>
/// <param name="Name">The file name.</param>
internal sealed record ExportFile(Stream Stream, string ContentType, string Name);

/// <summary>
/// The files of finished exports. They can hold personal data: only the user who asked gets one, for an hour, and then it is deleted without waiting
/// for the next export (spec EVT §9, HIS §12).
/// </summary>
internal sealed class ExportFiles(string directory, TimeProvider time) : BackgroundService
{
    /// <summary>How long a file is served.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    /// <summary>How often expired files are looked for.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

    /// <summary>Creates an empty file.</summary>
    public FileStream Create(string extension)
    {
        Directory.CreateDirectory(directory);
        return new FileStream(Path.Combine(directory, $"{Guid.NewGuid():N}.{extension}"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    /// <summary>Opens the file of a finished job of the given kind for the user who started it; null when there is none or it expired.</summary>
    public ExportFile? Open(JobInfo? job, string kind, UserId user)
    {
        if (job is not { Status: JobStatus.Succeeded, Result: { } result } || job.Owner != user || !string.Equals(job.Kind, kind, StringComparison.Ordinal)
            || job.FinishedAt is not { } finished || time.GetUtcNow() - finished > Retention)
        {
            return null;
        }

        var path = Path.Combine(directory, Path.GetFileName(result.GetProperty("file").GetString())!);
        if (!File.Exists(path))
        {
            return null;
        }

        return new ExportFile(
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete),
            Path.GetExtension(path) switch
            {
                ".csv" => "text/csv; charset=utf-8",
                ".json" => "application/json; charset=utf-8",
                _ => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            },
            result.GetProperty("name").GetString()!);
    }

    /// <summary>Deletes the files older than <see cref="Retention"/>, also those of before a restart.</summary>
    public void Sweep()
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory))
        {
            try
            {
                if (time.GetUtcNow() - new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) > Retention)
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use: the next sweep tries again.
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval, time);
        try
        {
            do
            {
                Sweep();
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }
}
