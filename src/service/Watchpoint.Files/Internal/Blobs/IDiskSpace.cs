namespace Watchpoint.Files.Internal.Blobs;

internal interface IDiskSpace
{
    /// <summary>Free bytes on the volume of <paramref name="path"/>.</summary>
    long AvailableBytes(string path);
}

internal sealed class DriveDiskSpace : IDiskSpace
{
    public long AvailableBytes(string path)
    {
        var full = Path.GetFullPath(path);

        // Windows takes a drive root; elsewhere any folder of the volume (statvfs).
        return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(full)! : full).AvailableFreeSpace;
    }
}
