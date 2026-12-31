using System.Text;

namespace Watchpoint.Host;

/// <summary>Writes <c>watchpoint.json</c> so that it is the old one or the new one, complete, also on a full disk (spec HST §4).</summary>
internal static class SettingsFile
{
    /// <summary>
    /// Writes the whole file beside the old one, then puts it in its place in one step: a reader never sees an empty or
    /// partial file. The access rights stay, a new file is for the account of the service only, a link stays a link. Only where
    /// the file cannot be exchanged (it is mounted by itself, its folder is read-only) it is written in place.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="json">Its new content.</param>
    /// <exception cref="IOException">It cannot be written, e.g. the disk is full; the old file is unchanged.</exception>
    /// <exception cref="UnauthorizedAccessException">The rights do not allow it; the old file is unchanged.</exception>
    public static void Replace(string path, string json)
    {
        var content = Encoding.UTF8.GetBytes(json);
        var target = File.Exists(path) ? File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path : path;
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                // It can hold secrets.
                options.UnixCreateMode = File.Exists(target) ? File.GetUnixFileMode(target) : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(temp, options))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(target))
            {
                File.Replace(temp, target, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temp, target);
            }
        }
        catch (Exception ex) when (CannotBeExchanged(ex) && File.Exists(target))
        {
            WriteInPlace(target, content);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>The folder does not take a new file, or the file cannot be replaced by another one. Never a full disk.</summary>
    private static bool CannotBeExchanged(Exception ex)
    {
        const int Busy = 16; // EBUSY: mounted by itself
        const int ReadOnly = 30; // EROFS
        const int Shared = 32; // ERROR_SHARING_VIOLATION: another program has it open
        const int NotRemoved = 1175; // ERROR_UNABLE_TO_REMOVE_REPLACED: the same
        return ex is UnauthorizedAccessException
            || (ex is IOException && (OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is Shared or NotRemoved : ex.HResult is Busy or ReadOnly));
    }

    /// <summary>
    /// Takes the room first, with spaces after the old settings, which are still the old settings; then one write replaces all of
    /// it. So a full disk is found before anything is lost. Only a power cut during that write can leave a mixture.
    /// </summary>
    private static void WriteInPlace(string path, byte[] content)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
        var old = new byte[stream.Length];
        stream.ReadExactly(old);
        var room = Spaces(content.Length - old.Length);
        byte[] whole = [.. content, .. Spaces(old.Length - content.Length)];
        try
        {
            stream.Write(room);
            stream.Flush(flushToDisk: true);
            stream.Position = 0;
            stream.Write(whole);
            stream.SetLength(content.Length);
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            stream.Position = 0;
            stream.Write(old);
            stream.SetLength(old.Length);
            stream.Flush(flushToDisk: true);
            throw;
        }
    }

    private static byte[] Spaces(int count) => Encoding.UTF8.GetBytes(new string(' ', Math.Max(count, 0)));
}
