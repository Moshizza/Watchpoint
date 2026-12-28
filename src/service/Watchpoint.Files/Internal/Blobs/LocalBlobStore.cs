using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Internal.Blobs;

/// <summary>
/// Content-addressed files below one folder (spec FIL §5): <c>tmp/&lt;uuid&gt;</c>, then
/// <c>blobs/&lt;aa&gt;/&lt;bb&gt;/&lt;sha256&gt;</c>. Every path is built here from a UUID or a computed hash; nothing of a
/// client's reaches the disk.
/// </summary>
internal sealed partial class LocalBlobStore(string root, IDiskSpace disk, long minFreeBytes)
{
    private const string Damaged = ".damaged";
    private const int BufferSize = 81920;
    private const long RecheckBytes = 8 * 1024 * 1024;

    public string Root => root;

    /// <summary>Whether <paramref name="length"/> more bytes leave the reserve free.</summary>
    public bool HasRoomFor(long length)
    {
        Directory.CreateDirectory(Tmp);
        return disk.AvailableBytes(root) - minFreeBytes >= length;
    }

    /// <summary>Streams to a temporary file, hashing and flushing it; stops as soon as a limit is passed.</summary>
    public async Task<Result<TempBlob>> WriteTempAsync(Stream content, long maxBytes, Action<ReadOnlySpan<byte>>? inspect, CancellationToken ct)
    {
        Directory.CreateDirectory(Tmp);
        var path = Path.Combine(Tmp, Guid.CreateVersion7().ToString("N"));
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var keep = false;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            long budget = disk.AvailableBytes(root) - minFreeBytes;
            var recheckAt = RecheckBytes;
            var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
            await using (file.ConfigureAwait(false))
            {
                int read;
                while ((read = await content.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
                {
                    size += read;
                    if (size > maxBytes)
                    {
                        return Error.Unprocessable(FileErrors.SizeTooLarge, ("limit", maxBytes));
                    }

                    // Other uploads fill the same volume: look again from time to time.
                    if (size > recheckAt)
                    {
                        budget = size - read + disk.AvailableBytes(root) - minFreeBytes;
                        recheckAt = size + RecheckBytes;
                    }

                    if (size > budget)
                    {
                        return Error.Unavailable(FileErrors.DiskFull);
                    }

                    hash.AppendData(buffer, 0, read);
                    inspect?.Invoke(buffer.AsSpan(0, read));
                    try
                    {
                        await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                    catch (IOException ex) when (IsDiskFull(ex))
                    {
                        return Error.Unavailable(FileErrors.DiskFull);
                    }
                }

                try
                {
                    file.Flush(flushToDisk: true);
                }
                catch (IOException ex) when (IsDiskFull(ex))
                {
                    return Error.Unavailable(FileErrors.DiskFull);
                }
            }

            keep = true;
            return new TempBlob(path, size, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (!keep)
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>
    /// Moves a temporary file to its place, atomically. It replaces an existing blob of the same content, so that storing
    /// known and new content do the same work.
    /// </summary>
    public void Commit(TempBlob temp)
    {
        var path = PathOf(temp.Sha256);
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        try
        {
            File.Move(temp.Path, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && File.Exists(path) && new System.IO.FileInfo(path).Length == temp.Size)
        {
            // Windows does not replace a file that is being read; the one there has the same content.
            return;
        }

        // A damaged copy that was set aside is of no use any more.
        Delete(new System.IO.FileInfo(path + Damaged));
        FlushDirectories(folder);
    }

    /// <summary>Takes damaged content out of the way, so that nobody reads it, and keeps it for whoever looks into it.</summary>
    public void SetAside(string sha256)
    {
        var path = PathOf(sha256);
        if (File.Exists(path))
        {
            File.Move(path, path + Damaged, overwrite: true);
        }
    }

    /// <summary>Whether content of this hash was found damaged here and a good copy has not come yet.</summary>
    public bool IsSetAside(string sha256) => File.Exists(PathOf(sha256) + Damaged);

    /// <summary>Removes a blob, also a damaged one; the bytes freed.</summary>
    public long Delete(string sha256) =>
        Delete(new System.IO.FileInfo(PathOf(sha256))) + Delete(new System.IO.FileInfo(PathOf(sha256) + Damaged));

    private static long Delete(System.IO.FileInfo file)
    {
        if (!file.Exists)
        {
            return 0;
        }

        var length = file.Length;
        file.Delete();
        return length;
    }

    /// <summary>Every blob on the disk, also a damaged one that was set aside.</summary>
    public IEnumerable<string> Enumerate() => Enumerate("*");

    /// <summary>The blobs that were set aside.</summary>
    public IEnumerable<string> EnumerateSetAside() => Enumerate("*" + Damaged);

    private IEnumerable<string> Enumerate(string pattern)
    {
        var folder = Path.Combine(root, "blobs");
        if (!Directory.Exists(folder))
        {
            yield break;
        }

        foreach (var path in Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(path);
            name = name.EndsWith(Damaged, StringComparison.Ordinal) ? name[..^Damaged.Length] : name;
            if (name.Length == 64 && name.All(char.IsAsciiHexDigitLower))
            {
                yield return name;
            }
        }
    }

    /// <summary>The file a resumable upload is assembled in; it survives a restart, unlike <c>tmp</c>.</summary>
    public string UploadPath(Guid session) => Path.Combine(root, "uploads", session.ToString("N"));

    /// <summary>Writes one chunk in place: exactly <paramref name="length"/> bytes, or nothing is counted.</summary>
    public async Task<Result> WriteChunkAsync(Guid session, long offset, long length, Stream content, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.Combine(root, "uploads"));
        if (!HasRoomFor(length))
        {
            return Error.Unavailable(FileErrors.DiskFull);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var file = new FileStream(UploadPath(session), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, BufferSize, useAsync: true);
            await using (file.ConfigureAwait(false))
            {
                file.Position = offset;
                var left = length;
                int read;
                while (left > 0 && (read = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, BufferSize)), ct).ConfigureAwait(false)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    await file.FlushAsync(ct).ConfigureAwait(false);
                    left -= read;
                }

                if (left > 0 || await content.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) > 0)
                {
                    return Error.Unprocessable(FileErrors.UploadRangeInvalid);
                }

                file.Flush(flushToDisk: true);
            }

            return Result.Success();
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            return Error.Unavailable(FileErrors.DiskFull);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void DeleteUpload(Guid session)
    {
        // A session that never received a byte has no folder to delete from.
        if (File.Exists(UploadPath(session)))
        {
            File.Delete(UploadPath(session));
        }
    }

    /// <summary>The assembled files on the disk, with the time each was last written.</summary>
    public IEnumerable<(Guid Session, DateTimeOffset Written)> EnumerateUploads()
    {
        var folder = Path.Combine(root, "uploads");
        foreach (var path in Directory.Exists(folder) ? Directory.GetFiles(folder) : [])
        {
            if (Guid.TryParseExact(Path.GetFileName(path), "N", out var session))
            {
                yield return (session, new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero));
            }
        }
    }

    /// <summary>
    /// Writes a piece of content that comes in pieces, behind the <paramref name="offset"/> bytes that are there already; what is behind them, from a piece
    /// that came only half, is written over. The pieces survive a restart.
    /// </summary>
    /// <returns>The bytes written; <see langword="null"/> when what should be before the piece is not there.</returns>
    public async Task<Result<long?>> AppendPieceAsync(string sha256, long offset, Stream content, long length, CancellationToken ct)
    {
        Directory.CreateDirectory(Pieces);
        if (!HasRoomFor(length))
        {
            return Error.Unavailable(FileErrors.DiskFull);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var file = new FileStream(PiecesOf(sha256), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
            await using (file.ConfigureAwait(false))
            {
                if (file.Length < offset)
                {
                    return (long?)null;
                }

                file.SetLength(offset);
                file.Position = offset;
                long written = 0;
                int read;
                while (written <= length && (read = await content.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    written += read;
                }

                await file.FlushAsync(ct).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
                return written;
            }
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            return Error.Unavailable(FileErrors.DiskFull);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>All pieces are there: hashes them together. The file is removed unless it is committed.</summary>
    public async Task<TempBlob> JoinPiecesAsync(string sha256, CancellationToken ct)
    {
        var file = new FileStream(PiecesOf(sha256), FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        await using (file.ConfigureAwait(false))
        {
            return new TempBlob(PiecesOf(sha256), file.Length, Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)));
        }
    }

    /// <summary>The contents of which some pieces are here.</summary>
    public IReadOnlyList<string> EnumeratePieces() => Directory.Exists(Pieces) ? [.. Directory.GetFiles(Pieces).Select(f => Path.GetFileName(f))] : [];

    public void DeletePieces(string sha256)
    {
        if (File.Exists(PiecesOf(sha256)))
        {
            File.Delete(PiecesOf(sha256));
        }
    }

    public bool Exists(string sha256) => File.Exists(PathOf(sha256));

    public FileStream? TryOpen(string sha256)
    {
        try
        {
            return new FileStream(PathOf(sha256), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, BufferSize, useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Removes what a crash left in <c>tmp</c>; call only when nothing is uploading (node start).</summary>
    public int CleanTemp()
    {
        if (!Directory.Exists(Tmp))
        {
            return 0;
        }

        var files = Directory.GetFiles(Tmp);
        foreach (var file in files)
        {
            File.Delete(file);
        }

        return files.Length;
    }

    private string Tmp => Path.Combine(root, "tmp");

    private string Pieces => Path.Combine(root, "pieces");

    private string PiecesOf(string sha256) => Path.Combine(Pieces, Path.GetFileName(PathOf(sha256)));

    private string PathOf(string sha256) => sha256.Length == 64 && sha256.All(char.IsAsciiHexDigitLower)
        ? Path.Combine(root, "blobs", sha256[..2], sha256[2..4], sha256)
        : throw new InvalidOperationException("Not a SHA-256.");

    // ENOSPC and EDQUOT on Linux; ERROR_HANDLE_DISK_FULL and ERROR_DISK_FULL on Windows.
    private static bool IsDiskFull(IOException ex) => OperatingSystem.IsWindows()
        ? (ex.HResult & 0xFFFF) is 39 or 112
        : ex.HResult is 28 or 122;

    // A rename survives a power cut only once its folder is flushed too; Windows (NTFS) journals it.
    private void FlushDirectories(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        for (string? current = folder; current is not null && current.Length >= root.Length; current = Path.GetDirectoryName(current))
        {
            var descriptor = Open(current, 0);
            if (descriptor < 0)
            {
                throw new IOException($"Cannot open a blob folder (errno {Marshal.GetLastPInvokeError()}).");
            }

            try
            {
                if (FSync(descriptor) != 0)
                {
                    throw new IOException($"Cannot flush a blob folder (errno {Marshal.GetLastPInvokeError()}).");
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

/// <summary>A written and flushed temporary file; disposing removes it unless it was committed.</summary>
internal sealed record TempBlob(string Path, long Size, string Sha256) : IDisposable
{
    public void Dispose() => File.Delete(Path);
}
