using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>A file of Linux that counts only when root made it (spec LIC §5.1).</summary>
internal static class RootFile
{
    private const int CurrentFolder = -100;
    private const int NoFollow = 0x100;
    private const int EmptyPath = 0x1000;
    private const uint Basic = 0x7FF;
    private const int TypeMask = 0xF000;
    private const int Folder = 0x4000;
    private const int Regular = 0x8000;
    private const int OthersWrite = 0x12;

    /// <summary>Reads the file when it, and the folder it is in, belong to <paramref name="owner"/> and nobody else may write them.</summary>
    /// <param name="path">The file.</param>
    /// <param name="owner">The user id it must have: 0, root; another one in tests.</param>
    /// <returns>Its text, or <see langword="null"/> when it is not there or does not count.</returns>
    public static string? TryRead(string path, uint owner = 0)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(path))
        {
            return null;
        }

        using var handle = File.OpenHandle(path);
        var (opened, named, folder) = (Of(handle), Of(path), Of(Path.GetDirectoryName(path)!));
        if (!Is(opened, Regular) || !Is(folder, Folder) || opened!.Value.File != named?.File)
        {
            return null;
        }

        using var reader = new StreamReader(new FileStream(handle, FileAccess.Read));
        return reader.ReadToEnd();

        bool Is(Status? status, int type) => status is { } s && (s.Mode & TypeMask) == type && s.Owner == owner && (s.Mode & OthersWrite) == 0;
    }

    /// <summary>The user id a file or folder belongs to.</summary>
    internal static uint? OwnerOf(string path) => Of(path)?.Owner;

    private static Status? Of(string path)
    {
        var buffer = new byte[256];
        return StatX(CurrentFolder, Encoding.UTF8.GetBytes(path + '\0'), NoFollow, Basic, buffer) == 0 ? Status.Read(buffer) : null;
    }

    private static Status? Of(SafeFileHandle handle)
    {
        var buffer = new byte[256];
        var result = StatX((int)handle.DangerousGetHandle(), [0], EmptyPath, Basic, buffer);
        GC.KeepAlive(handle);
        return result == 0 ? Status.Read(buffer) : null;
    }

    [DllImport("libc", EntryPoint = "statx", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int StatX(int folder, byte[] path, int flags, uint mask, byte[] buffer);

    // struct statx of the kernel: the same on every processor.
    private readonly record struct Status(uint Owner, int Mode, (ulong Inode, uint Major, uint Minor) File)
    {
        public static Status Read(ReadOnlySpan<byte> buffer) => new(
            MemoryMarshal.Read<uint>(buffer[20..]), MemoryMarshal.Read<ushort>(buffer[28..]),
            (MemoryMarshal.Read<ulong>(buffer[32..]), MemoryMarshal.Read<uint>(buffer[136..]), MemoryMarshal.Read<uint>(buffer[140..])));
    }
}
