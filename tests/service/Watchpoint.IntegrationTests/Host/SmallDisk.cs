using System.Diagnostics;
using System.Globalization;
using Shouldly;
using Xunit;

namespace Watchpoint.IntegrationTests.Host;

/// <summary>A real disk of some megabytes (Linux: a file system in memory). Needs the right to mount: root, or <c>sudo</c> without a password as in CI.</summary>
internal sealed class SmallDisk : IDisposable
{
    private readonly bool _sudo;

    private SmallDisk(string path, bool sudo) => (Path, _sudo) = (path, sudo);

    public string Path { get; }

    public static SmallDisk Create(string path, int megabytes)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "A small disk is only made on Linux.");
        Directory.CreateDirectory(path);
        foreach (var sudo in new[] { false, true })
        {
            if (Run(sudo, "mount", "-t", "tmpfs", "-o", Options(megabytes), "watchpoint-test", path))
            {
                return new SmallDisk(path, sudo);
            }
        }

        Environment.GetEnvironmentVariable("CI").ShouldBeNull("CI runs the tests of a full disk: it can mount.");
        Assert.Skip("No right to mount a small disk.");
        return null!;
    }

    /// <summary>Mounts one file by itself at <paramref name="target"/>, as a container does; it stays until <see cref="Unmount"/>.</summary>
    public void MountFile(string file, string target) => Run(_sudo, "mount", "--bind", file, target).ShouldBeTrue();

    public void Unmount(string target) => Run(_sudo, "umount", "-l", target);

    /// <summary>Writes a file until nothing more fits.</summary>
    public void Fill()
    {
        using var stream = new FileStream(System.IO.Path.Combine(Path, "filler"), FileMode.Append, FileAccess.Write, FileShare.Read, bufferSize: 0);
        var block = new byte[4096];
        Should.Throw<IOException>(() =>
        {
            while (true)
            {
                stream.Write(block);
            }
        });
    }

    public void Resize(int megabytes) => Run(_sudo, "mount", "-o", "remount," + Options(megabytes), Path).ShouldBeTrue();

    public void Dispose() => Run(_sudo, "umount", "-l", Path);

    private static string Options(int megabytes) => string.Create(CultureInfo.InvariantCulture, $"size={megabytes}m,mode=0777");

    private static bool Run(bool sudo, string program, params string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(sudo ? "sudo" : program, sudo ? ["-n", program, .. arguments] : arguments) { RedirectStandardError = true })!;
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
