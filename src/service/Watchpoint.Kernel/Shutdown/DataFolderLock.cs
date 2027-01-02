namespace Watchpoint.Kernel.Shutdown;

/// <summary>
/// One data folder belongs to one running process: a node (spec HST §4) or a remote integration host (spec IHO §8). <c>&lt;Data&gt;/node.lock</c> is held open until the process ends, and the system itself
/// releases it then, also after a crash or a power cut. The file stays behind, is empty and says nothing by itself: nobody has to delete it. The processes
/// that the owner starts do not inherit it.
/// </summary>
/// <param name="folder">The data folder.</param>
public sealed class DataFolderLock(string folder) : IDisposable
{
    /// <summary>The name of the file in the data folder.</summary>
    public const string FileName = "node.lock";

    private FileStream? _held;
    private FileStream? _again;

    /// <summary>Gets the file.</summary>
    public string FilePath { get; } = Path.Combine(folder, FileName);

    /// <summary>
    /// Gets a value indicating whether the system refused to open the file a second time, as it must. When it did not, as on some network shares, another
    /// service may get the folder too.
    /// </summary>
    public bool IsProven => _held is not null && _again is null;

    /// <summary>Takes the folder, which must exist, for this process. Changes no file.</summary>
    /// <returns><see langword="false"/> when another process has it.</returns>
    /// <exception cref="IOException">The file cannot be opened for another reason.</exception>
    /// <exception cref="UnauthorizedAccessException">The rights do not allow it.</exception>
    public bool TryTake()
    {
        _held ??= Open();
        if (_held is null)
        {
            return false;
        }

        // Where this succeeds it stays open: on such a file system closing one of the two can release the lock of both.
        _again ??= Open();
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _again?.Dispose();
        _held?.Dispose();
        (_again, _held) = (null, null);
    }

    private FileStream? Open()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            BufferSize = 0,

            // Windows: others may read it, so the folder can be copied; they cannot write, so they cannot take it. Linux: only None is an exclusive lock.
            Share = OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            return new FileStream(FilePath, options);
        }
        catch (IOException ex) when (IsTaken(ex))
        {
            return null;
        }
    }

    private static bool IsTaken(IOException ex)
    {
        const int SharingViolation = 32;
        const int LockViolation = 33;
        const int WouldBlockLinux = 11;
        const int WouldBlockMac = 35;
        return OperatingSystem.IsWindows()
            ? (ex.HResult & 0xFFFF) is SharingViolation or LockViolation
            : ex.HResult == (OperatingSystem.IsMacOS() ? WouldBlockMac : WouldBlockLinux);
    }
}
