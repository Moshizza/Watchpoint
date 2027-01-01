using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Export;

/// <summary>Settings of the export (section <c>Reports:Export</c>).</summary>
internal sealed class ExportOptions
{
    public const string Section = "Reports:Export";

    /// <summary>Gets the folders a schedule may choose, by name. They stand in the settings of the node only, because it writes there with its own rights.</summary>
    public Dictionary<string, string> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets how long the files of one report may take.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>A file to write: its name without the ending, the ending, and what is in it.</summary>
internal sealed record ExportFile(string Name, string Extension, Func<CancellationToken, Task<Stream>> OpenAsync);

/// <summary>A file that is written and has its name not yet.</summary>
internal sealed record PreparedFile(string Temporary, string Name, string Extension);

/// <summary>What is in the export could not be read: that is not the fault of the folder.</summary>
internal sealed class ExportSourceException(Exception inner) : Exception("A file to export could not be read.", inner);

/// <summary>
/// The export folders of this node (spec RPT §8.6). One may be a share that is gone, full or never answers: every access has a time limit, and while one
/// still hangs no other is begun, so a dead share costs one thread and nobody else waits.
/// </summary>
internal sealed partial class ExportFolders(IOptions<ExportOptions> options, TimeProvider time, ILogger<ExportFolders> logger)
{
    /// <summary>A folder with less is full.</summary>
    public const long MinFree = 50L * 1024 * 1024;

    private const string Prefix = ".watchpoint-";
    private static readonly TimeSpan _probeLimit = TimeSpan.FromSeconds(30);

    /// <summary>What did not end in time and still runs.</summary>
    private readonly ConcurrentDictionary<string, Task> _hanging = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string?> _problems = new(StringComparer.OrdinalIgnoreCase);
    private volatile IReadOnlyList<string> _unknown = [];

    /// <summary>The names a schedule can choose.</summary>
    public IReadOnlyList<string> Names => [.. options.Value.Folders.Keys.Order(StringComparer.OrdinalIgnoreCase)];

    public bool Has(string name) => options.Value.Folders.ContainsKey(name);

    /// <summary>What is wrong with the folders, and with those that schedules name and this node does not have.</summary>
    public IReadOnlyList<(string Name, string? Problem)> Problems =>
        [.. Names.Select(n => (n, _problems.GetValueOrDefault(n))), .. _unknown.Where(n => !Has(n)).Select(n => (n, (string?)ReportErrors.ExportNotAllowedCode))];

    /// <summary>Looks at the folders: whether they are there, can be written and have room.</summary>
    /// <param name="used">The names that schedules use.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task CheckAsync(IEnumerable<string> used, CancellationToken ct)
    {
        _unknown = [.. used.Where(n => !Has(n)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
        await Task.WhenAll(Names.Select(name => UseAsync(name, _probeLimit, (path, _) =>
        {
            var temporary = Temporary(path);
            using (new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return Task.FromResult(Free(path) is < MinFree ? throw new IOException("Full.", 28) : true);
        }, ct, look: true))).ConfigureAwait(false);
    }

    /// <summary>Writes files under names nobody looks at; <see cref="CommitAsync"/> gives them their own.</summary>
    /// <returns>The files, without those that are there already with the same content; or what is wrong with the folder.</returns>
    public Task<(IReadOnlyList<PreparedFile>? Files, string? Problem)> PrepareAsync(string folder, IReadOnlyList<ExportFile> files, CancellationToken ct) => UseAsync(folder, options.Value.Timeout, async (path, limit) =>
    {
        Sweep(path);
        List<PreparedFile> prepared = [];
        try
        {
            foreach (var file in files)
            {
                var temporary = Temporary(path);
                prepared.Add(new PreparedFile(temporary, file.Name, file.Extension));
                await WriteAsync(file, temporary, limit).ConfigureAwait(false);
                if (FreeName(path, file.Name, file.Extension, temporary) is not { } name)
                {
                    File.Delete(temporary);
                    prepared.RemoveAt(prepared.Count - 1);
                }
                else
                {
                    prepared[^1] = prepared[^1] with { Name = name };
                }
            }

            return (IReadOnlyList<PreparedFile>)prepared;
        }
        catch
        {
            Remove(prepared);
            throw;
        }
    }, ct);

    /// <summary>Gives the files their names, all of them at once complete; nothing is overwritten.</summary>
    /// <returns>The names; or what is wrong with the folder.</returns>
    public Task<(IReadOnlyList<string>? Names, string? Problem)> CommitAsync(string folder, IReadOnlyList<PreparedFile> files, CancellationToken ct) => UseAsync(folder, options.Value.Timeout, (path, limit) =>
    {
        try
        {
            List<string> names = [];
            foreach (var file in files)
            {
                limit.ThrowIfCancellationRequested();
                var name = file.Name;
                while (!TryRename(file.Temporary, Path.Combine(path, name + file.Extension)))
                {
                    // Taken since it was chosen.
                    name = FreeName(path, file.Name, file.Extension, null)!;
                }

                names.Add(name + file.Extension);
            }

            return Task.FromResult<IReadOnlyList<string>>(names);
        }
        catch
        {
            Remove(files);
            throw;
        }
    }, ct);

    /// <summary>Takes back what was prepared and is not wanted.</summary>
    public Task DiscardAsync(string folder, IReadOnlyList<PreparedFile> files, CancellationToken ct) => UseAsync(folder, options.Value.Timeout, (_, _) =>
    {
        Remove(files);
        return Task.FromResult(true);
    }, ct);

    private async Task<(T? Value, string? Problem)> UseAsync<T>(string name, TimeSpan limit, Func<string, CancellationToken, Task<T>> work, CancellationToken ct, bool look = false)
        where T : notnull
    {
        if (!options.Value.Folders.TryGetValue(name, out var path))
        {
            return (default, ReportErrors.ExportNotAllowedCode);
        }

        if (_hanging.TryGetValue(name, out var before) && !before.IsCompleted)
        {
            return (default, ReportErrors.ExportSlowCode);
        }

        // Not disposed: work that hangs still looks at it.
        var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var task = Task.Run(() => Path.IsPathFullyQualified(path) && Directory.Exists(path) ? work(path, stop.Token) : throw new DirectoryNotFoundException($"{path} is not there, or it is no full path."), CancellationToken.None);
        string? problem = null;
        Exception? reason = null;
        try
        {
            return (await task.WaitAsync(limit, time, ct).ConfigureAwait(false), null);
        }
        catch (TimeoutException ex) when (!task.IsCompleted)
        {
            reason = ex;
            problem = ReportErrors.ExportSlowCode;
            _hanging[name] = task;
            await stop.CancelAsync().ConfigureAwait(false);
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception ex) when (ProblemOf(ex) is { } found)
        {
            (problem, reason) = (found, ex);
        }
        finally
        {
            // Only a look at the folder says that it is well: a report that was written says nothing about the room that is left.
            if (problem is not null || (look && task.IsCompletedSuccessfully))
            {
                Note(name, problem, reason);
            }
        }

        return (default, problem);
    }

    private void Note(string name, string? problem, Exception? reason)
    {
        var before = _problems.GetValueOrDefault(name);
        _problems[name] = problem;
        if (problem is not null && problem != before)
        {
            LogProblem(name, problem, reason);
        }
    }

    internal static string? ProblemOf(Exception ex) => ex switch
    {
        DirectoryNotFoundException or DriveNotFoundException => ReportErrors.ExportMissingCode,
        UnauthorizedAccessException => ReportErrors.ExportNotWritableCode,

        // ENOSPC and EDQUOT; the disk full, handle disk full and quota of Windows.
        IOException { HResult: 28 or 122 or unchecked((int)0x80070070) or unchecked((int)0x80070027) or unchecked((int)0x8007050F) } => ReportErrors.ExportFullCode,

        // EROFS and write protected.
        IOException { HResult: 30 or unchecked((int)0x80070013) } => ReportErrors.ExportNotWritableCode,
        IOException => ReportErrors.ExportFailedCode,
        _ => null,
    };

    private static string Temporary(string folder) => Path.Combine(folder, $"{Prefix}{Guid.NewGuid():N}.tmp");

    /// <summary>What is free there; <see langword="null"/> when the system does not say, as for a share by its network name on Windows.</summary>
    private static long? Free(string path)
    {
        try
        {
            return new DriveInfo(path).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task WriteAsync(ExportFile file, string temporary, CancellationToken ct)
    {
        Stream source;
        try
        {
            source = await file.OpenAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ExportSourceException(ex);
        }

        await using (source.ConfigureAwait(false))
        {
            var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using (target.ConfigureAwait(false))
            {
                var buffer = new byte[81920];
                while (await ReadAsync(source, buffer, ct).ConfigureAwait(false) is > 0 and var read)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }

                target.Flush(flushToDisk: true);
            }
        }
    }

    private static async Task<int> ReadAsync(Stream source, byte[] buffer, CancellationToken ct)
    {
        try
        {
            return await source.ReadAsync(buffer, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ExportSourceException(ex);
        }
    }

    /// <summary>The first name that is free: "name", "name (2)", "name (3)"…</summary>
    /// <returns><see langword="null"/> when a file of these names has the content of <paramref name="temporary"/>: a node that stopped wrote it before.</returns>
    private static string? FreeName(string folder, string name, string extension, string? temporary)
    {
        for (var n = 1; ; n++)
        {
            var candidate = n == 1 ? name : $"{name} ({n})";
            var path = Path.Combine(folder, candidate + extension);
            if (!IsTaken(path))
            {
                return candidate;
            }

            if (temporary is not null && SameContent(path, temporary))
            {
                return null;
            }
        }
    }

    private static bool IsTaken(string path) => Path.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private static bool SameContent(string path, string temporary)
    {
        var (there, mine) = (new FileInfo(path), new FileInfo(temporary));
        if (!there.Exists || there.LinkTarget is not null || there.Length != mine.Length || there.Length == 0)
        {
            return false;
        }

        try
        {
            using var a = there.OpenRead();
            using var b = mine.OpenRead();
            return System.Security.Cryptography.SHA256.HashData(a).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(b));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Open in another program, or not ours to read: another name then.
            return false;
        }
    }

    /// <summary>Gives a file its name, unless that is taken.</summary>
    private static bool TryRename(string from, string to)
    {
        if (OperatingSystem.IsLinux())
        {
            const int CurrentFolder = -100, NoReplace = 1;
            try
            {
                if (RenameAt2(CurrentFolder, from, CurrentFolder, to, NoReplace) == 0)
                {
                    return true;
                }

                if (Marshal.GetLastPInvokeError() == 17)
                {
                    return false;
                }
            }
            catch (EntryPointNotFoundException)
            {
                // An older C library.
            }

            // Not every share knows it. Only one node writes at a time, so looking first is enough there.
            if (IsTaken(to))
            {
                return false;
            }

            File.Move(from, to, overwrite: true);
            return true;
        }

        try
        {
            File.Move(from, to, overwrite: false);
            return true;
        }
        catch (IOException) when (IsTaken(to))
        {
            return false;
        }
    }

    /// <summary>What a node that stopped left behind.</summary>
    private void Sweep(string folder) => Remove([.. new DirectoryInfo(folder).EnumerateFiles(Prefix + "*.tmp").Where(f => f.LastWriteTimeUtc < time.GetUtcNow().UtcDateTime.AddDays(-1))
        .Select(f => new PreparedFile(f.FullName, string.Empty, string.Empty))]);

    private static void Remove(IReadOnlyList<PreparedFile> files)
    {
        foreach (var file in files)
        {
            try
            {
                File.Delete(file.Temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next sweep does it.
            }
        }
    }

    [LibraryImport("libc", EntryPoint = "renameat2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RenameAt2(int fromFolder, string from, int toFolder, string to, uint flags);

    [LoggerMessage(EventId = 3282, Level = LogLevel.Warning, Message = "The export folder {Folder} does not work: {Problem}")]
    private partial void LogProblem(string folder, string problem, Exception? exception);
}
