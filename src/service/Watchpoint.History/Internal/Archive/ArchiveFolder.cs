using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Archive;

/// <summary>A failure of the archive that an administrator has to look at.</summary>
internal sealed class ArchiveException(string reason) : Exception("The history archive failed: " + reason)
{
    /// <summary>What is wrong, for the log and the health item.</summary>
    public string Reason { get; } = reason;
}

/// <summary>
/// The archive below one folder (spec HIS §11): <c>events/2026/11/03.parquet</c>, further rows of the day in <c>03.2.parquet</c>. A file has
/// its name only once it is flushed and read back.
/// </summary>
internal sealed partial class ArchiveFolder(string root, IArchiveFormat format)
{
    /// <summary>Holds the identity of the archive: a share that is not mounted is an empty folder without it.</summary>
    public const string Marker = "watchpoint-archive-id";

    private const int BufferSize = 81920;

    /// <summary>The identity of the folder, or null without one.</summary>
    public async Task<Guid?> GetIdAsync(CancellationToken ct)
    {
        if (!Directory.Exists(root))
        {
            throw new ArchiveException("folder_missing");
        }

        var path = Path.Combine(root, Marker);
        if (!File.Exists(path))
        {
            return null;
        }

        return Guid.TryParse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), out var id) ? id : throw new ArchiveException("marker_unreadable");
    }

    /// <summary>Gives the folder an identity.</summary>
    public async Task SetIdAsync(Guid id, CancellationToken ct)
    {
        var path = Path.Combine(root, Marker);
        var file = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        await using (file.ConfigureAwait(false))
        {
            await file.WriteAsync(System.Text.Encoding.ASCII.GetBytes(id.ToString("D")), ct).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
        }

        File.Move(path + ".tmp", path, overwrite: false);
        FlushFolders(root);
    }

    /// <summary>The numbers and full paths of the files of a day.</summary>
    public IReadOnlyList<(int Number, string Path)> Files(string table, DateOnly day)
    {
        var folder = Path.GetDirectoryName(FullPath(RelativePath(table, day, 1)))!;
        if (!Directory.Exists(folder))
        {
            return [];
        }

        var found = new List<(int, string)>();
        foreach (var path in Directory.EnumerateFiles(folder, $"{day.Day:00}.*"))
        {
            var parts = Path.GetFileName(path).Split('.');
            if (string.Equals(parts[^1], format.Extension, StringComparison.Ordinal))
            {
                if (parts.Length == 2)
                {
                    found.Add((1, path));
                }
                else if (parts.Length == 3 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                {
                    found.Add((number, path));
                }
            }
        }

        return found;
    }

    /// <summary>Whether a noted file is there, with its size.</summary>
    public bool Holds(HistoryArchiveFile file)
    {
        var info = new FileInfo(FullPath(file.Path));
        return info.Exists && info.Length == file.Bytes;
    }

    /// <summary>Reads a whole file that has its name but no note, for its note.</summary>
    public async Task<HistoryArchiveFile> DescribeAsync(HistoryArchiveTable table, DateOnly day, int number, CancellationToken ct)
    {
        var relative = RelativePath(table.Table, day, number);
        var file = OpenRead(FullPath(relative));
        await using (file.ConfigureAwait(false))
        {
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
            file.Position = 0;
            long count = 0;
            await foreach (var rows in format.ReadAsync(file, table.Columns, ct).ConfigureAwait(false))
            {
                count += rows.Count;
            }

            return new HistoryArchiveFile(number, relative, count, file.Length, hash);
        }
    }

    /// <summary>The newest version of every row in the files of a day: the greatest (generation, version), see <see cref="HistoryArchiveTable.Generation"/>.</summary>
    public async Task<Dictionary<Guid, (long Generation, long Version)>> KnownAsync(HistoryArchiveTable table, DateOnly day, CancellationToken ct)
    {
        var known = new Dictionary<Guid, (long Generation, long Version)>();
        HistoryArchiveColumn[] columns = [.. new[] { table.Key, table.Version, table.Generation }
            .Where(name => name is not null)
            .Select(name => table.Columns.Single(c => string.Equals(c.Name, name, StringComparison.Ordinal)))];
        foreach (var (_, path) in Files(table.Table, day))
        {
            var file = OpenRead(path);
            await using (file.ConfigureAwait(false))
            {
                await foreach (var rows in format.ReadAsync(file, columns, ct).ConfigureAwait(false))
                {
                    var ids = (Guid?[])rows.Columns[0];
                    var versions = columns.Length > 1 ? (long?[])rows.Columns[1] : null;
                    var generations = columns.Length > 2 ? (long?[])rows.Columns[2] : null;
                    for (var i = 0; i < rows.Count; i++)
                    {
                        var version = (generations?[i] ?? 0, versions?[i] ?? 0);
                        var id = ids[i] ?? throw new InvalidDataException("A row of the archive has no id.");
                        known[id] = known.TryGetValue(id, out var other) && other.CompareTo(version) > 0 ? other : version;
                    }
                }
            }
        }

        return known;
    }

    /// <summary>Writes, flushes, reads back and compares a file, and only then gives it its name. It never replaces a file.</summary>
    public async Task<HistoryArchiveFile> WriteAsync(HistoryArchiveTable table, DateOnly day, int number, IAsyncEnumerable<HistoryArchiveRows> rows, CancellationToken ct)
    {
        var relative = RelativePath(table.Table, day, number);
        var path = FullPath(relative);
        var temporary = path + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            using var written = new ArchiveDigest(table.Columns.Count);
            var output = new FileStream(temporary, FileMode.Create, FileAccess.ReadWrite, FileShare.None, BufferSize, useAsync: true);
            await using (output.ConfigureAwait(false))
            {
                await format.WriteAsync(output, table, Metadata(table.Table, day), DigestedAsync(rows, written), ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            var count = written.Rows;
            var (hash, bytes) = await VerifyAsync(temporary, table, written.Finish(), ct).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: false);
            FlushFolders(Path.GetDirectoryName(path)!);
            return new HistoryArchiveFile(number, relative, count, bytes, hash);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static async IAsyncEnumerable<HistoryArchiveRows> DigestedAsync(IAsyncEnumerable<HistoryArchiveRows> rows, ArchiveDigest digest)
    {
        await foreach (var batch in rows.ConfigureAwait(false))
        {
            digest.Add(batch);
            yield return batch;
        }
    }

    private static Dictionary<string, string> Metadata(string table, DateOnly day) => new(StringComparer.Ordinal)
    {
        ["watchpoint.table"] = table,
        ["watchpoint.day"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["watchpoint.timezone"] = "UTC",
        ["watchpoint.schema"] = "1",
    };

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder is gone; the next pass writes the same name again.
        }
    }

    private string RelativePath(string table, DateOnly day, int number) => string.Create(
        CultureInfo.InvariantCulture,
        $"{table}/{day.Year:0000}/{day.Month:00}/{day.Day:00}{(number == 1 ? string.Empty : "." + number.ToString(CultureInfo.InvariantCulture))}.{format.Extension}");

    private string FullPath(string relative) => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    private async Task<(string Hash, long Bytes)> VerifyAsync(string path, HistoryArchiveTable table, string expected, CancellationToken ct)
    {
        var file = OpenRead(path);
        await using (file.ConfigureAwait(false))
        {
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
            file.Position = 0;
            using var read = new ArchiveDigest(table.Columns.Count);
            await foreach (var rows in format.ReadAsync(file, table.Columns, ct).ConfigureAwait(false))
            {
                read.Add(rows);
            }

            return string.Equals(read.Finish(), expected, StringComparison.Ordinal) ? (hash, file.Length) : throw new ArchiveException("verification");
        }
    }

    /// <summary>A rename survives a power cut only once its folder is flushed too; Windows (NTFS) journals it.</summary>
    private void FlushFolders(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const int NotSupported = 22; // EINVAL: some network shares cannot flush a folder.
        for (string? current = folder; current is not null && current.Length >= root.TrimEnd('/').Length; current = Path.GetDirectoryName(current))
        {
            var descriptor = Open(current, 0);
            if (descriptor < 0)
            {
                throw new IOException($"Cannot open an archive folder (errno {Marshal.GetLastPInvokeError()}).");
            }

            try
            {
                if (FSync(descriptor) != 0 && Marshal.GetLastPInvokeError() is not NotSupported and var error)
                {
                    throw new IOException($"Cannot flush an archive folder (errno {error}).");
                }
            }
            finally
            {
                _ = Close(descriptor);
            }
        }
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int FSync(int descriptor);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int descriptor);
}
