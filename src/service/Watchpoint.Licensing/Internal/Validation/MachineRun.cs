namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>Since when the machine runs, by a counter that nobody sets.</summary>
internal interface IMachineRun
{
    /// <summary>Gets an id of this start of the machine, or <see langword="null"/> when the system gives none.</summary>
    string? Boot { get; }

    /// <summary>Gets whether every start surely has another id.</summary>
    bool Certain { get; }

    /// <summary>Gets how long it has been running.</summary>
    TimeSpan Uptime { get; }
}

/// <summary>The machine this service runs on: Linux gives a start an id, Windows counts them.</summary>
internal sealed class MachineRun : IMachineRun
{
    private const string Linux = "/proc/sys/kernel/random/boot_id";
    private const string Windows = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";

    public string? Boot { get; } = Read();

    // The number of Windows belongs to its prefetcher. Nothing promises that it goes up when that is switched off, or after a fast start.
    public bool Certain => !OperatingSystem.IsWindows();

    public TimeSpan Uptime => TimeSpan.FromMilliseconds(Environment.TickCount64);

    private static string? Read()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return Microsoft.Win32.Registry.GetValue(Windows, "BootId", null) is int count ? count.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            }

            return File.Exists(Linux) ? File.ReadAllText(Linux).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
