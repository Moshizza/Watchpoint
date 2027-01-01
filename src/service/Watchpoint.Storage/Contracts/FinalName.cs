using System.Runtime.InteropServices;

namespace Watchpoint.Storage.Contracts;

/// <summary>
/// A file that is there completely or not at all, and that never replaces another one (spec STO §7.6), also when several processes make it at once: it is
/// written and flushed under a name of its own (<see cref="TemporaryFor"/>), and then gets its name in one step (<see cref="TryGiveName"/>).
/// </summary>
public static partial class FinalName
{
    private const string LeftSuffix = ".tmp";
    private const int CurrentFolder = -100; // AT_FDCWD
    private const uint NoReplace = 1; // RENAME_NOREPLACE
    private const int NotPermitted = 1; // EPERM: how some file systems say that they have no hard links
    private const int Taken = 17; // EEXIST
    private const int Invalid = 22; // EINVAL
    private const int NoSuchCall = 38; // ENOSYS
    private const int NotSupported = 95; // EOPNOTSUPP

    /// <summary>A name beside the file that no other process uses.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The path for its content until it is complete.</returns>
    public static string TemporaryFor(string path) => path + "." + Guid.NewGuid().ToString("N") + LeftSuffix;

    /// <summary>
    /// The last step: the complete file gets its name; <see cref="FlushFolder"/> then makes it last. On Linux File.Move looks first and renames then, so two processes at
    /// once could replace a file. A hard link fails when the name is taken; where the file system has none, a rename that may not replace does it.
    /// </summary>
    /// <param name="temporary">The complete and flushed file, in the same folder. It is gone afterwards when it got the name.</param>
    /// <param name="path">The name.</param>
    /// <returns><see langword="false"/> when the name is taken: that file is untouched, and <paramref name="temporary"/> is still there.</returns>
    /// <exception cref="IOException">The file cannot get the name for another reason, which its <see cref="Exception.HResult"/> tells as .NET itself does.</exception>
    public static bool TryGiveName(string temporary, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(temporary);
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                File.Move(temporary, path, overwrite: false); // refused by the system itself when the name is taken
                return true;
            }
            catch (IOException) when (File.Exists(path) && File.Exists(temporary))
            {
                return false;
            }
        }

        if (Link(temporary, path) == 0)
        {
            File.Delete(temporary);
        }
        else if (Marshal.GetLastPInvokeError() == Taken)
        {
            return false;
        }
        else if (!TryRename(temporary, path, out var error))
        {
            if (error == Taken)
            {
                return false;
            }

            if (error is not (NotPermitted or Invalid or NoSuchCall or NotSupported))
            {
                throw Failed($"Cannot give {path} its name", error);
            }

            // Neither is there (some network and cloud folders): all that is left is to look first.
            try
            {
                File.Move(temporary, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path) && File.Exists(temporary))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Opens such a file. On Windows it has its name a moment before the step that gave it is over, and until then only a reader that shares the deletion is let in.
    /// Who reads it stops nobody either: the content never changes once the file has its name.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="bufferSize">The buffer; 0 for none.</param>
    /// <param name="options">How it is read.</param>
    /// <returns>The file, open for reading.</returns>
    public static FileStream OpenRead(string path, int bufferSize = 4096, FileOptions options = FileOptions.None) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize, options);

    /// <summary>
    /// Removes what earlier attempts left when they were cut. Only once the file itself is there: a process that still writes has lost then. Even so
    /// its file is left alone while it is open.
    /// </summary>
    /// <param name="path">The file.</param>
    public static void RemoveLeft(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        foreach (var left in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "." + new string('?', 32) + LeftSuffix))
        {
            try
            {
                // Shared with readers: the file can be a second name of the finished one, which another process reads.
                new FileStream(left, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.DeleteOnClose).Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still written, or removed meanwhile; the next time tries again.
            }
        }
    }

    /// <summary>A new name survives a power cut only once its folder is flushed too; Windows (NTFS) journals it.</summary>
    /// <param name="folder">The folder.</param>
    /// <exception cref="IOException">The folder cannot be opened or flushed.</exception>
    public static void FlushFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var descriptor = Open(folder, 0);
        if (descriptor < 0)
        {
            throw Failed($"Cannot open {folder}", Marshal.GetLastPInvokeError());
        }

        try
        {
            if (FSync(descriptor) != 0 && Marshal.GetLastPInvokeError() is not Invalid and var error) // some network shares cannot flush a folder
            {
                throw Failed($"Cannot flush {folder}", error);
            }
        }
        finally
        {
            _ = Close(descriptor);
        }
    }

    /// <summary>The rename of Linux that fails when the name is taken; other systems and old C libraries do not have it.</summary>
    internal static bool TryRename(string temporary, string path, out int error)
    {
        try
        {
            error = RenameAt2(CurrentFolder, temporary, CurrentFolder, path, NoReplace) == 0 ? 0 : Marshal.GetLastPInvokeError();
        }
        catch (EntryPointNotFoundException)
        {
            error = NotSupported;
        }

        return error == 0;
    }

    /// <summary>With the number of the system where .NET puts it, so that a full or read-only disk is known by it at this step too.</summary>
    private static IOException Failed(string what, int error) => new($"{what} (errno {error}): {Marshal.GetPInvokeErrorMessage(error)}", error);

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string existing, string added);

    [LibraryImport("libc", EntryPoint = "renameat2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RenameAt2(int fromFolder, string from, int toFolder, string to, uint flags);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int FSync(int descriptor);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int descriptor);
}
