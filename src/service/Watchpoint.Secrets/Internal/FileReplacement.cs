using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Watchpoint.Secrets.Internal;

/// <summary>
/// Gives a complete file the name of another one, in one step (spec SEC §6.3). On Linux a reader never hinders that. On Windows <see cref="File.Move(string, string, bool)"/>
/// is refused while anybody has the old file open; the rename that Windows has for this leaves the old content to a reader that shares the deletion
/// (<see cref="SecureFiles.ReadAll"/>), and the name is the new file's at once.
/// </summary>
internal static class FileReplacement
{
    private const uint Delete = 0x00010000;
    private const uint Synchronize = 0x00100000;
    private const int RenameInfoEx = 22; // FileRenameInfoEx
    private const uint ReplaceIfExists = 0x1;
    private const uint PosixSemantics = 0x2;
    private const int InvalidFunction = 1;
    private const int AccessDenied = 5;
    private const int NotSupported = 50;
    private const int InvalidParameter = 87;

    /// <summary>The last step: <paramref name="temporary"/> is complete and flushed, in the same folder.</summary>
    /// <param name="temporary">The new file. It is gone afterwards.</param>
    /// <param name="path">The name; a file that has it is replaced.</param>
    public static void Replace(string temporary, string path)
    {
        if (!OperatingSystem.IsWindows() || !TryRename(temporary, path))
        {
            File.Move(temporary, path, overwrite: true);
        }
    }

    /// <returns><see langword="false"/> when the file system does not know this rename (FAT, some network folders).</returns>
    [SupportedOSPlatform("windows")]
    private static bool TryRename(string temporary, string path)
    {
        using var file = CreateFileW(Path.GetFullPath(temporary), Delete | Synchronize, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        if (file.IsInvalid)
        {
            throw Failed(path, Marshal.GetLastPInvokeError());
        }

        var request = Request(Path.GetFullPath(path));
        if (SetFileInformationByHandle(file, RenameInfoEx, request, (uint)request.Length))
        {
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        return error is InvalidFunction or NotSupported or InvalidParameter ? false : throw Failed(path, error);
    }

    /// <summary>FILE_RENAME_INFO: the flags, no root folder, the length of the name in bytes, the name.</summary>
    private static byte[] Request(string path)
    {
        var name = Encoding.Unicode.GetBytes(path);
        var length = 2 * IntPtr.Size;
        var request = new byte[length + sizeof(uint) + name.Length + (2 * sizeof(char))];
        BitConverter.TryWriteBytes(request, ReplaceIfExists | PosixSemantics);
        BitConverter.TryWriteBytes(request.AsSpan(length), name.Length);
        name.CopyTo(request, length + sizeof(uint));
        return request;
    }

    /// <summary>The same kinds of error as those of <see cref="File.Move(string, string, bool)"/>.</summary>
    private static Exception Failed(string path, int error)
    {
        var what = $"Cannot replace {path}: {new Win32Exception(error).Message}";
        return error == AccessDenied ? new UnauthorizedAccessException(what) : new IOException(what, unchecked((int)0x80070000) | error);
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] information, uint size);
}
