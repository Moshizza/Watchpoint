namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>
/// Writes a small local file so that a stop in the middle, also a power cut, leaves the old content, never half of the new one. One writer
/// at a time for each file: the run gate of the validator, or the gate of the clock guard.
/// </summary>
internal static class AtomicFile
{
    public static void Write(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
            stream.Flush(flushToDisk: true); // else the new name can reach the disk before the content
        }

        File.Move(temporary, path, overwrite: true);
    }
}
